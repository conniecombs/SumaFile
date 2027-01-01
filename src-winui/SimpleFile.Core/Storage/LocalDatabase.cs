using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core.Storage;

/// <summary>
/// The SQLite library shipped with Windows. A connection belongs to one operation,
/// statements are reused for scans, and only constant SQL is passed to Execute.
/// </summary>
internal sealed class LocalDatabaseException(string message) : IOException(message);

internal sealed class LocalDatabase : SafeHandleZeroOrMinusOneIsInvalid
{
    private const int Interrupted = 9;
    private const int Row = 100;
    private const int Done = 101;
    private const string Library = "winsqlite3.dll";
    private readonly bool _checkpoint;
    private readonly CancellationToken _token;
    private CancellationTokenRegistration _registration;

    public LocalDatabase(string path, CancellationToken token = default, bool readOnly = false)
        : this(path, token, readOnly, immutable: false) { }

    // A clean WAL-mode database can still acquire -shm and -wal files on
    // read-only open. Only use this while the caller pins the actual file
    // against write and rename and has excluded outstanding journals.
    internal static LocalDatabase OpenCheckpoint(string path, CancellationToken ct) =>
        new(path, ct, readOnly: true, immutable: true);

    private LocalDatabase(string path, CancellationToken token, bool readOnly, bool immutable)
        : base(true)
    {
        _token = token;
        _checkpoint = immutable;
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Expected an absolute database path.", nameof(path));
        if (!readOnly) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var flags = (readOnly ? 1 : 6) | 0x10000;
        if (immutable)
        {
            var location = new Uri(path, UriKind.Absolute);
            if (!location.IsFile || location.IsUnc || location.LocalPath != path)
                throw new InvalidDataException("Expected a local checkpoint path.");
            path = location.AbsoluteUri + "?immutable=1";
            flags |= 0x40; // SQLITE_OPEN_URI
        }
        var status = sqlite3_open_v2(path, out var address, flags, IntPtr.Zero);
        SetHandle(address);
        try
        {
            Check(status);
            Check(sqlite3_busy_timeout(this, 3000));
            _registration = token.UnsafeRegister(static state =>
            {
                var db = (LocalDatabase)state!;
                if (!db.IsClosed && !db.IsInvalid) sqlite3_interrupt(db.DangerousGetHandle());
            }, this);
            Execute("PRAGMA temp_store=FILE; PRAGMA cache_size=-16384; PRAGMA foreign_keys=ON;");
            if (immutable) Execute("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    protected override bool ReleaseHandle()
    {
        _registration.Dispose();
        return sqlite3_close_v2(handle) == 0;
    }

    private void Check(int result)
    {
        if (result == 0) return;
        if (result == Interrupted) _token.ThrowIfCancellationRequested();
        var message = IsInvalid ? null : Marshal.PtrToStringUni(sqlite3_errmsg16(this));
        throw new LocalDatabaseException($"Local database ({result}) {message ?? "could not be opened"}");
    }

    public void Execute(string sql)
    {
        _token.ThrowIfCancellationRequested();
        Check(sqlite3_exec(this, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
    }

    public int Changes => sqlite3_changes(this);

    public long Scalar(string sql)
    {
        using var query = Prepare(sql);
        return query.Read() ? query.Long(0) : 0;
    }

    public Statement Prepare(string sql) => new(this, sql);
    public Transaction Begin() => new(this);
    public Transaction BeginRead() => new(this, readOnly: true);

    public sealed class Transaction : IDisposable
    {
        private readonly LocalDatabase _db;
        private bool _finished;
        public Transaction(LocalDatabase db, bool readOnly = false)
        {
            _db = db;
            _db.Execute(readOnly ? "BEGIN" : "BEGIN IMMEDIATE");
        }

        public void Commit()
        {
            _db.Execute("COMMIT");
            _finished = true;
        }

        public void Dispose()
        {
            if (!_finished && !_db.IsClosed)
                sqlite3_exec(_db, "ROLLBACK", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public sealed class Statement : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly LocalDatabase _db;
        internal Statement(LocalDatabase db, string sql) : base(true)
        {
            _db = db;
            db._token.ThrowIfCancellationRequested();
            db.Check(sqlite3_prepare_v2(db, sql, -1, out var address, IntPtr.Zero));
            SetHandle(address);
        }
        protected override bool ReleaseHandle() => sqlite3_finalize(handle) == 0;
        public Statement Bind(int index, string? value)
        {
            _db.Check(value is null ? sqlite3_bind_null(this, index)
                : sqlite3_bind_text16(this, index, value, checked(value.Length * 2), new IntPtr(-1)));
            return this;
        }
        public Statement Bind(int index, long value)
        {
            _db.Check(sqlite3_bind_int64(this, index, value));
            return this;
        }
        public void Reset()
        {
            _db.Check(sqlite3_reset(this));
            _db.Check(sqlite3_clear_bindings(this));
        }
        public bool Read()
        {
            _db._token.ThrowIfCancellationRequested();
            var result = sqlite3_step(this);
            if (result is Row or Done) return result == Row;
            _db.Check(result);
            return false;
        }
        public void Run()
        {
            while (Read()) { }
            Reset();
        }
        public long Long(int column) => sqlite3_column_int64(this, column);
        public int Int(int column) => checked((int)Long(column));
        public string? String(int column)
        {
            var value = Marshal.PtrToStringUni(sqlite3_column_text16(this, column));
            // Matching only the prefix before a NUL could authorize a
            // different filename, receipt or setting than the engine reads.
            if (_db._checkpoint && value is not null && value.Length * 2 != sqlite3_column_bytes16(this, column))
                throw new InvalidDataException("Embedded null in checkpoint text.");
            return value;
        }
        public string Text(int column) => String(column) ?? "";
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close_v2(IntPtr db);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_busy_timeout(LocalDatabase db, int milliseconds);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void sqlite3_interrupt(IntPtr db);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_errmsg16(LocalDatabase db);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_exec(LocalDatabase db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr data, IntPtr message);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(LocalDatabase db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int size, out IntPtr statement, IntPtr tail);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_finalize(IntPtr statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_reset(Statement statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_clear_bindings(Statement statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_changes(LocalDatabase db);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_bind_null(Statement statement, int index);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_bind_int64(Statement statement, int index, long value);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_bind_text16(Statement statement, int index, [MarshalAs(UnmanagedType.LPWStr)] string value, int size, IntPtr lifetime);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_step(Statement statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern long sqlite3_column_int64(Statement statement, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_text16(Statement statement, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_column_bytes16(Statement statement, int column);
}
