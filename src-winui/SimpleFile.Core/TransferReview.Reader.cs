using System.IO.Compression;
using System.Text.Json;

namespace SimpleFile.Core;

internal sealed partial class TransferReview
{
    private sealed class PassReader(Search page)
    {
        private enum Field { None, Source, Destination, Error, Bytes, Omitted, Additions }
        private enum Addition { None, File, Created, Removed }

        private byte[] _buffer = new byte[64 * 1024];
        private int _pass;
        private bool _hasChildren, _skipRow;
        private TransferReviewScope _group;
        private bool _wanted, _omitted, _merged;
        private Field _field;
        private Addition _addition;
        private readonly TextBuffer _source = new(), _destination = new(), _error = new(), _relative = new();
        private ulong _bytes;

        // A single private buffer per field keeps paths valid across JSON
        // blocks. The buffers and JSON input are reused across retry passes.
        private sealed class TextBuffer
        {
            private char[] _buffer = [];
            private int _length;
            private string? _prefix;
            private char[] _joined = [];

            internal ReadOnlySpan<char> Value => _buffer.AsSpan(0, _length);

            internal void Clear()
            {
                _length = 0;
                _prefix = null;
            }

            internal void Read(ref Utf8JsonReader reader)
            {
                Clear();
                if (reader.TokenType == JsonTokenType.Null) return;
                // Decoding UTF-8 and unescaping JSON never increases the
                // number of UTF-16 code units above the encoded byte count.
                var size = reader.ValueSpan.Length;
                if (_buffer.Length < size) _buffer = new char[Math.Max(size, _buffer.Length * 2)];
                _length = reader.CopyString(_buffer);
            }

            internal ReadOnlySpan<char> WithChild(ReadOnlySpan<char> relative)
            {
                if (relative.IsEmpty) return Value;
                var newRoot = _prefix is null;
                _prefix ??= PathRules.JoinPath(Value.ToString(), "");
                var length = _prefix.Length + relative.Length;
                if (_joined.Length < length)
                {
                    _joined = new char[Math.Max(length, _joined.Length * 2)];
                    newRoot = true;
                }
                if (newRoot) _prefix.AsSpan().CopyTo(_joined);
                relative.CopyTo(_joined.AsSpan(_prefix.Length));
                return _joined.AsSpan(0, length);
            }
        }

        internal void Read(int pass, byte[] snapshot, bool hasChildren, CancellationToken token)
        {
            _pass = pass;
            _hasChildren = hasChildren;
            _wanted = false;
            using var compressed = new MemoryStream(snapshot, writable: false);
            using var stream = new DeflateStream(compressed, CompressionMode.Decompress);
            var pending = 0;
            var state = new JsonReaderState();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var count = stream.Read(_buffer.AsSpan(pending));
                var length = count + pending;
                var reader = new Utf8JsonReader(_buffer.AsSpan(0, length), count == 0, state);
                while (reader.Read())
                {
                    Token(ref reader);
                    if (page.Full) return;
                }
                if (count == 0) return;
                state = reader.CurrentState;
                pending = length - (int)reader.BytesConsumed;
                if (pending == _buffer.Length)
                {
                    // One escaped long Windows path may span multiple blocks.
                    if (_buffer.Length >= 1024 * 1024) throw new InvalidDataException(
                        "One field is too large to display. Save the report to read the full details.");
                    Array.Resize(ref _buffer, _buffer.Length * 2);
                }
                else if (pending != 0)
                    _buffer.AsSpan((int)reader.BytesConsumed, pending).CopyTo(_buffer);
            }
        }

        private void Token(ref Utf8JsonReader reader)
        {
            var depth = reader.CurrentDepth;
            if (depth == 1 && reader.TokenType == JsonTokenType.PropertyName)
            {
                _group = reader.GetString() switch
                {
                    "committed" => TransferReviewScope.Completed,
                    "skipped" => TransferReviewScope.Skipped,
                    "failures" => TransferReviewScope.Failed,
                    "pending" => TransferReviewScope.Pending,
                    "kept" => TransferReviewScope.Kept,
                    _ => TransferReviewScope.All,
                };
                _wanted = _group != TransferReviewScope.All && page.Includes(_group);
                return;
            }
            if (!_wanted) return;
            if (depth == 2)
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        // An off-page merge may contain the first visible
                        // child. Its roots must still be read in full.
                        _skipRow = !page.MetadataOnly && (_group != TransferReviewScope.Completed || !_hasChildren)
                            && page.CountWithoutReading();
                        if (_skipRow) break;
                        _source.Clear();
                        _destination.Clear();
                        _error.Clear();
                        _field = Field.None;
                        _addition = Addition.None;
                        _omitted = _merged = false;
                        _bytes = 0;
                        break;
                    case JsonTokenType.EndObject:
                        if (_skipRow) break;
                        page.Visit(_pass, _group, _source.Value, _destination.Value, _error.Value, _bytes, _omitted,
                            _merged ? "Merged" : null);
                        break;
                    case JsonTokenType.String when _group == TransferReviewScope.Pending:
                        if (page.CountWithoutReading()) break;
                        _source.Read(ref reader);
                        page.Visit(_pass, _group, _source.Value, default);
                        break;
                }
            }
            else if (!_skipRow)
            {
                if (depth == 3) ReadField(ref reader);
                else if (_group == TransferReviewScope.Completed && !page.MetadataOnly)
                    ReadAddition(ref reader);
            }
        }

        private void ReadField(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                _field = reader.ValueTextEquals("source"u8) ? Field.Source
                    : reader.ValueTextEquals("destination"u8) ? Field.Destination
                    : reader.ValueTextEquals("metadataOmitted"u8) ? Field.Omitted
                    : reader.ValueTextEquals("additions"u8) ? Field.Additions
                    : reader.ValueTextEquals("error"u8) ? Field.Error
                    : reader.ValueTextEquals("bytes"u8) ? Field.Bytes : Field.None;
            }
            else if (_field == Field.Omitted) _omitted = reader.GetBoolean();
            else if (_field == Field.Additions && reader.TokenType == JsonTokenType.StartObject) _merged = true;
            else if (_field == Field.Source) _source.Read(ref reader);
            else if (_field == Field.Destination) _destination.Read(ref reader);
            else if (_field == Field.Error) _error.Read(ref reader);
            else if (_field == Field.Bytes) _bytes = reader.GetUInt64();
        }

        private void ReadAddition(ref Utf8JsonReader reader)
        {
            var depth = reader.CurrentDepth;
            if (depth == 4 && reader.TokenType == JsonTokenType.PropertyName)
                _addition = reader.ValueTextEquals("files"u8) ? Addition.File
                    : reader.ValueTextEquals("createdDirectories"u8) ? Addition.Created
                    : reader.ValueTextEquals("removedSourceDirectories"u8) ? Addition.Removed : Addition.None;
            else if (depth == 5 && reader.TokenType == JsonTokenType.String && _addition != Addition.None)
            {
                // Additions precede their parent in the results. Metadata
                // omissions apply only to the merge, never its children.
                if (page.CountWithoutReading()) return;
                _relative.Read(ref reader);
                var from = _addition == Addition.Created ? default : _source.WithChild(_relative.Value);
                var to = _addition == Addition.Removed ? default : _destination.WithChild(_relative.Value);
                page.Visit(_pass, _group, from, to, addition: _addition switch
                {
                    Addition.Created => "Created folder",
                    Addition.Removed => "Removed folder",
                    _ => null,
                });
            }
        }
    }
}
