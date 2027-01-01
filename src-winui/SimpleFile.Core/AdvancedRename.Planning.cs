using SimpleFile.Ipc;

namespace SimpleFile.Core;

public static partial class AdvancedRename
{
    private static IEnumerable<AdvancedRenameTarget> OrderTargets(IReadOnlyList<AdvancedRenameTarget> targets,
        AdvancedRenamePlan plan, DateTimeOffset now)
    {
        var natural = Comparer<string>.Create(EntryPresentation.TextOrder(naturalSort: true));
        DateTimeOffset? Modified(AdvancedRenameTarget target) => FileVariables.From(target.Entry, now).Date("modified");
        return plan.OrderBy switch
        {
            "selection" => targets,
            "name" => targets.OrderBy(t => t.Entry.Name, natural),
            "descending" => targets.OrderByDescending(t => t.Entry.Name, natural),
            "oldest" => targets.OrderBy(t => Modified(t) ?? DateTimeOffset.MaxValue),
            "newest" => targets.OrderByDescending(Modified),
            "largest" => targets.OrderByDescending(t => t.Entry.Size),
            "smallest" => targets.OrderBy(t => t.Entry.Size),
            "folder" => targets.OrderBy(t => t.ParentPath, natural).ThenBy(t => t.Entry.Name, natural),
            _ => throw new InvalidDataException("Choose a valid numbering order.")
        };
    }

    private static List<AdvancedRenamePreviewRow> PlanRows(IReadOnlyList<AdvancedRenameTarget> targets,
        AdvancedRenamePlan plan, DateTimeOffset now, CancellationToken token)
    {
        var rule = string.IsNullOrWhiteSpace(plan.When) ? null : FileExpression.Parse(plan.When, requirePredicate: true);
        var template = plan.TemplateEnabled ? new RenameTemplate(plan.TemplatePattern) : null;
        var folders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<AdvancedRenamePreviewRow>();
        var position = 0;
        foreach (var target in OrderTargets(targets, plan, now))
        {
            token.ThrowIfCancellationRequested();
            var index = plan.OrderBy == "selection" ? target.Index : position;
            position++;
            if (plan.NumberPerFolder)
            {
                index = folders.GetValueOrDefault(target.ParentPath);
                if (!plan.NumberMatchesOnly) folders[target.ParentPath] = index + 1;
            }
            if (!PassesFilter(target.Entry, plan) ||
                rule is not null && !rule.Matches(FileVariables.From(target.Entry, now, position))) continue;
            if (plan.NumberMatchesOnly)
            {
                if (plan.NumberPerFolder) folders[target.ParentPath] = index + 1;
                else index = rows.Count;
            }
            var name = BuildName(target.Entry, index, plan, now, template);
            rows.Add(new()
            {
                Changed = !string.Equals(name, target.Entry.Name, StringComparison.Ordinal),
                Detail = target.ParentPath,
                NewName = name,
                OldName = target.Entry.Name,
                ParentPath = target.ParentPath,
                Path = target.Entry.Path,
                IsDirectory = target.Entry.IsDir
            });
        }
        return rows;
    }

    private static void CheckConflicts(List<AdvancedRenamePreviewRow> rows, bool number, bool checkFileSystem,
        CancellationToken token)
    {
        var wanted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var moving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var key = TargetKey(row.ParentPath, row.NewName);
            wanted[key] = wanted.GetValueOrDefault(key) + 1;
            if (row.Changed) moving.Add(TargetKey(row.ParentPath, row.OldName));
            else taken.Add(key);
        }

        bool Occupied(string parent, string name, string key)
        {
            if (taken.Contains(key)) return true;
            if (!checkFileSystem || moving.Contains(key)) return false;
            try { _ = File.GetAttributes(PathRules.JoinPath(parent, name)); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var key = TargetKey(row.ParentPath, row.NewName);
            if (string.IsNullOrEmpty(row.NewName) || row.NewName is "." or "..") row.Error = "Invalid empty file name";
            else if (row.Changed && TransferArtifacts.IsRecoveryName(row.OldName)) row.Error = "Reserved for transfer recovery";
            else if (!IsValidFileName(row.NewName)) row.Error = "Invalid file name";
            else if (!number && wanted[key] > 1) row.Error = "Duplicate target name";
            if (row.Error is not null || !row.Changed) continue;

            try
            {
                if (Occupied(row.ParentPath, row.NewName, key))
                {
                    if (!number) { row.Error = "A file or folder already has this name"; continue; }
                    var (stem, ext) = row.IsDirectory ? (row.NewName, "") : SplitFileName(row.NewName);
                    var suffix = nextSuffix.GetValueOrDefault(key, 1);
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        if (suffix > 1_000_000) throw new IOException("No free numbered name was found.");
                        var candidate = JoinFileName($"{stem} ({suffix++})", ext);
                        if (!IsValidFileName(candidate)) { row.Error = "A numbered suffix would make this name invalid"; break; }
                        var candidateKey = TargetKey(row.ParentPath, candidate);
                        if (wanted.ContainsKey(candidateKey) || Occupied(row.ParentPath, candidate, candidateKey)) continue;
                        nextSuffix[key] = suffix;
                        row.ConflictNumbered = true;
                        row.NewName = candidate;
                        row.Changed = !string.Equals(candidate, row.OldName, StringComparison.Ordinal);
                        key = candidateKey;
                        break;
                    }
                }
                taken.Add(key);
                if (!checkFileSystem || !row.Changed || row.Error is not null) continue;
                row.ReviewedRevision = FileRevision.Read(row.Path);
                if (row.ReviewedRevision.Length == 0) row.Error = "The original is missing or cannot be identified";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                row.Error = error.Message;
            }
        }
    }

    public static void VerifyReviewed(IReadOnlyList<AdvancedRenamePreviewRow> changed, CancellationToken token = default)
    {
        foreach (var row in changed)
        {
            token.ThrowIfCancellationRequested();
            if (!row.Changed || row.Error is not null) throw new IOException("Review the rename preview again.");
            FileRevision.Require(row.Path, row.ReviewedRevision ?? "");
        }
    }
}
