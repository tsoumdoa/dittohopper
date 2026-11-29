using System.Text.Json;
using DittoHopper.Core;
using Microsoft.Win32.SafeHandles;
using FileKey = DittoHopper.Core.PathIdentity.FileKey;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>One file to write: the Model, the target, and the version of the file on disk that the review diffed (null: none).</summary>
public sealed record WriteJob(Model Model, string Path, FileVersion? Reviewed);

/// <summary>
/// What happened to one file: written (with its new version and, with Backup, where the old file went), or why not and
/// in what state every file was left.
/// </summary>
public sealed record WriteOutcome(string Path, bool Written, string Message, FileVersion? Version = null)
{
    /// <summary>The backup of the replaced file, when Backup kept one.</summary>
    public string? Backup { get; init; }

    /// <summary>Where the replaced file is when it couldn't be put back, made the backup, or deleted.</summary>
    public string? Recovery { get; init; }
}

/// <summary>
/// Write Model's write. No step ever overwrites an existing file, and the file replaced is exactly the one the review saw:
/// <list type="number">
/// <item>Every target is checked: unchanged on disk since the review (its version, or still absent), not open in Rhino, no
/// Rhino lock file beside it, not held by another program.</item>
/// <item>Each file's bytes go to a staging file created exclusively (<see cref="FileMode.CreateNew"/>) in the target's
/// folder. Only a name collision is retried; a staging file that fails is deleted.</item>
/// <item>Every target is checked again, and each one that exists is opened so nobody else can open, change or move it
/// until the write ends (<see cref="NativeFile.OpenExclusive"/>), its version read through that handle. A target the
/// review saw absent must still be absent.</item>
/// <item>Until the first file is replaced, the write is all or nothing: any failure above stops it, deletes every staging
/// file and folder it made, and leaves every target as it was.</item>
/// <item>Then file by file: the old file is renamed, through the handle that verified it, to a recovery name nothing
/// holds; the staged file is moved to the target with a move that refuses to replace a file; then the recovery file is
/// renamed to the backup name (Backup), or deleted. A failure stops the write there: files already replaced stay written,
/// the file that failed is put back when its name is free, and every outcome says where each file is.</item>
/// </list>
/// A journal beside each target (<c>~name.dittohopper-journal-….json</c>) records its progress while the write runs and is
/// deleted when it ends cleanly; one left by an interrupted write is reported by the next review (<see cref="Interrupted"/>).
/// Use on Rhino's UI thread, never during a solution.
/// </summary>
public static class ModelWrite
{
    /// <summary>
    /// Test hooks, each with the target path, a throw being a fault: after each staging file is written; once every target
    /// is staged; just before a target is locked (after its last check by path); just before the staged file is moved to
    /// the target (the old file already aside); just before the old file becomes the backup.
    /// </summary>
    internal static Action<string>? AfterTemp, AfterStaging, BeforeLock, BeforePublish, BeforeBackup;

    /// <summary>Test hook: each staging file's path, once it is created and before its bytes are written.</summary>
    internal static Action<string>? StagingCreated;

    /// <summary>The first backup name tried for <paramref name="path"/>: <c>name.bak.3dm</c> beside it.</summary>
    public static string BackupPath(string path) => Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".bak.3dm");

    /// <summary>
    /// A backup name for <paramref name="path"/> that overwrites nothing: <c>name.bak.3dm</c>, else <c>name.bak-2.3dm</c>
    /// and so on, skipping existing files and every file in <paramref name="reserved"/>.
    /// </summary>
    public static string UniqueBackup(string path, ISet<FileKey> reserved)
    {
        string folder = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path);
        for (int n = 1; ; n++)
        {
            string candidate = Path.Combine(folder, n == 1 ? $"{name}.bak.3dm" : $"{name}.bak-{n}.3dm");
            if (!File.Exists(candidate) && !Directory.Exists(candidate) && !reserved.Contains(PathIdentity.Of(candidate)) && Refusal(candidate, held: false) is null)
                return candidate;
        }
    }

    /// <summary>
    /// Why <paramref name="path"/> must not be written now, or null: it is open as a document in this Rhino (by file
    /// identity: Rhino's next save would overwrite the write), a Rhino lock file sits beside it (another Rhino session has
    /// it open), or another program holds it (checked only with <paramref name="held"/>: it opens the file for a moment).
    /// </summary>
    public static string? Refusal(string path, bool held = true)
    {
        var target = PathIdentity.Of(path);
        foreach (var doc in RhinoDoc.OpenDocuments(true))
            if (doc.Path is { Length: > 0 } open && PathIdentity.Of(open) == target)
                return "open in Rhino: close it or write elsewhere";
        foreach (string lockFile in LockFiles(path))
            if (File.Exists(lockFile)) return $"another Rhino has it open ({Path.GetFileName(lockFile)} beside it): close it there or write elsewhere";
        if (held && File.Exists(path))
        {
            try
            {
                using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return "another program holds it: close it there or write elsewhere";
            }
            catch (UnauthorizedAccessException)
            {
                return "it is read-only or not writable here";
            }
        }
        return null;
    }

    /// <summary>The lock files Rhino may keep beside an open model: <c>name.rhl</c> and <c>name.3dm.rhl</c>.</summary>
    public static IEnumerable<string> LockFiles(string path) =>
        [Path.ChangeExtension(path, ".rhl"), path + ".rhl"];

    /// <summary>A target as the review saw it: its version then (null: absent), checked against the disk now.</summary>
    private static string? Check(WriteJob job, bool held)
    {
        var now = FileVersion.Of(job.Path);
        if (now != job.Reviewed)
            return job.Reviewed is null ? "a file appeared there since this review; review again" : now is null
                ? "it was deleted or moved since this review; review again" : "changed on disk since this review; review again";
        if (job.Reviewed is null && Directory.Exists(job.Path)) return "a folder has that name";
        return Refusal(job.Path, held);
    }

    /// <summary>
    /// Opens an existing target so nobody else can open, change or move it, and checks through that handle that it is the
    /// version the review saw. Null when it is; otherwise why not, with no handle.
    /// </summary>
    private static string? Lock(string path, FileVersion reviewed, out SafeFileHandle? handle)
    {
        handle = NativeFile.OpenExclusive(path, out int error);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            handle = null;
            return error switch
            {
                NativeFile.SharingViolation or NativeFile.LockViolation => "another program holds it: close it there or write elsewhere",
                2 or 3 => "it was deleted or moved since this review; review again",
                5 => "it is read-only or not writable here",
                _ => $"it can't be opened (Windows error {error})",
            };
        }
        if (NativeFile.Query(handle)?.Version == reviewed) return null;
        handle.Dispose();
        handle = null;
        return "changed on disk since this review; review again";
    }

    /// <param name="planned">Every path the plan shows, unchanged files included: never used as a backup name.</param>
    public static IReadOnlyList<WriteOutcome> WriteAll(IReadOnlyList<WriteJob> jobs, bool backup, int version, IEnumerable<string>? planned = null)
    {
        int n = jobs.Count;
        var outcomes = new WriteOutcome?[n];
        for (int i = 0; i < n; i++)
            if (Check(jobs[i], held: true) is { } why) outcomes[i] = NotWritten(jobs[i].Path, why);
        if (outcomes.Any(o => o is not null)) return Stopped(jobs, outcomes);

        // Names the write will use: never a target, a planned file, a staging file or another backup.
        var reserved = new HashSet<FileKey>(jobs.Select(j => PathIdentity.Of(j.Path)).Concat((planned ?? []).Select(PathIdentity.Of)));
        var attempt = new Attempt();
        var staged = new string[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                byte[] bytes = ModelWriter.Bytes(jobs[i].Model, version);
                string folder = Path.GetDirectoryName(jobs[i].Path)!;
                attempt.CreateFolder(folder);
                staged[i] = attempt.Stage(folder, Path.GetFileNameWithoutExtension(jobs[i].Path), bytes);
                reserved.Add(PathIdentity.Of(staged[i]));
                AfterTemp?.Invoke(jobs[i].Path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            attempt.Undo();
            return [.. jobs.Select(j => NotWritten(j.Path, $"a staging file could not be written ({ex.Message.TrimEnd('.')}); no file was changed"))];
        }
        foreach (var job in jobs) AfterStaging?.Invoke(job.Path);

        var locks = new SafeFileHandle?[n];
        var journals = new Journal?[n];
        try
        {
            // Every target checked again and, if it exists, locked: from here on, the file replaced is the one verified.
            for (int i = 0; i < n; i++)
            {
                var job = jobs[i];
                string? why = Check(job, held: false);
                if (why is null)
                {
                    try { BeforeLock?.Invoke(job.Path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { why = ex.Message.TrimEnd('.'); }
                }
                if (why is null && job.Reviewed is { } reviewed) why = Lock(job.Path, reviewed, out locks[i]);
                else if (why is null && (File.Exists(job.Path) || Directory.Exists(job.Path))) why = "a file appeared there since this review; review again";
                if (why is not null) outcomes[i] = NotWritten(job.Path, why);
            }
            if (outcomes.Any(o => o is not null))
            {
                attempt.Undo();
                return Stopped(jobs, outcomes);
            }

            string batch = Guid.NewGuid().ToString("N")[..12];
            try
            {
                for (int i = 0; i < n; i++) journals[i] = Journal.Create(jobs[i].Path, batch, staged[i], [.. jobs.Select(j => j.Path)], attempt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                foreach (var j in journals) j?.Close();
                attempt.Undo();
                return [.. jobs.Select(j => NotWritten(j.Path, $"its progress journal could not be written ({ex.Message.TrimEnd('.')}); no file was changed"))];
            }

            for (int i = 0; i < n; i++)
            {
                outcomes[i] = Commit(jobs[i], staged[i], locks[i], backup, reserved, journals[i]!);
                if (outcomes[i]!.Written) continue;
                string stopped = Path.GetFileName(jobs[i].Path);
                for (int k = i + 1; k < n; k++)
                {
                    Delete(staged[k]);
                    journals[k]!.Delete();
                    outcomes[k] = NotWritten(jobs[k].Path, $"the write stopped at {stopped}, so this file was not written; it is untouched");
                }
                break;
            }
            // The write ended: the journals of files written cleanly go; those that left a file behind stay.
            foreach (var j in journals) if (j is { Completed: true }) j.Delete();
        }
        finally
        {
            foreach (var h in locks) h?.Dispose(); // closes, and deletes an old file marked for deletion
            foreach (var j in journals) j?.Close(); // an interrupted write leaves its journals as they were
        }
        // A file written over an earlier interrupted write: that write's journal is answered.
        for (int i = 0; i < n; i++)
            if (outcomes[i] is { Written: true, Recovery: null }) Journal.Clear(jobs[i].Path, except: journals[i]);
        return [.. outcomes.Select((o, i) => o ?? NotWritten(jobs[i].Path, "not written"))];
    }

    private static WriteOutcome NotWritten(string path, string why) => new(path, false, "not written: " + why);

    private static WriteOutcome[] Stopped(IReadOnlyList<WriteJob> jobs, WriteOutcome?[] outcomes)
    {
        string first = Path.GetFileName(jobs[Array.FindIndex(outcomes, o => o is not null)].Path);
        return [.. jobs.Select((j, i) => outcomes[i] ?? NotWritten(j.Path,
            $"{first} can't be written, and a write is all or nothing until its first file is replaced; no file was changed"))];
    }

    /// <summary>
    /// Writes one file, never overwriting one: the old file (locked by <paramref name="old"/>) goes aside under a recovery
    /// name, the staged file moves in, and the old file becomes the backup or is deleted. Says where every file is.
    /// </summary>
    private static WriteOutcome Commit(WriteJob job, string temp, SafeFileHandle? old, bool keepBackup, HashSet<FileKey> reserved, Journal journal)
    {
        string path = job.Path;
        if (old is null)
        {
            try
            {
                BeforePublish?.Invoke(path);
                File.Move(temp, path, overwrite: false); // refuses if a file appeared meanwhile
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                bool appeared = File.Exists(path) || Directory.Exists(path);
                Delete(temp);
                journal.Finish(File.Exists(temp) ? $"the new file is left at {temp}" : null);
                return NotWritten(path, (appeared ? "a file appeared there just before the write; it is untouched" : ex.Message.TrimEnd('.') + "; nothing was written there")
                    + (File.Exists(temp) ? $"; the new file is left at {temp}" : ""));
            }
            journal.Complete();
            return new WriteOutcome(path, true, "written (new file)", FileVersion.Of(path));
        }

        // The old file aside, through the handle that verified it: a name nothing holds (a rename never replaces).
        string? recovery = null;
        int error = 0;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            string candidate = Path.Combine(Path.GetDirectoryName(path)!, $"~{Path.GetFileNameWithoutExtension(path)}.dittohopper-old-{Guid.NewGuid():N}.tmp");
            error = NativeFile.Rename(old, candidate);
            if (error == 0) { recovery = candidate; break; }
            if (error != NativeFile.AlreadyExists) break;
        }
        if (recovery is null)
        {
            Delete(temp);
            journal.Delete();
            return NotWritten(path, $"the file couldn't be moved aside to be replaced (Windows error {error}); it is untouched");
        }
        recovery = NativeFile.FinalPath(old) ?? recovery; // where Windows says it is now
        reserved.Add(PathIdentity.Of(recovery));
        journal.Update("aside", recovery: recovery);

        try
        {
            BeforePublish?.Invoke(path);
            File.Move(temp, path, overwrite: false); // refuses if a file appeared in the moment the name was free
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            bool appeared = File.Exists(path) || Directory.Exists(path);
            var state = new List<string>();
            bool back = !appeared && NativeFile.Rename(old, path) == 0;
            state.Add(back ? "the original file was put back" : appeared
                ? $"a file appeared there just before the write and is untouched; the original file is kept at {recovery}"
                : $"the original file is kept at {recovery}");
            Delete(temp);
            state.Add(File.Exists(temp) ? $"the new file is left at {temp}" : "the new file was discarded");
            string message = $"{(appeared ? "a file appeared at the target" : ex.Message.TrimEnd('.'))}; {string.Join("; ", state)}";
            if (back && !File.Exists(temp)) journal.Delete();
            else journal.Finish(message);
            return NotWritten(path, message) with { Recovery = back ? null : recovery };
        }
        journal.Update("written", recovery: recovery);

        var version = FileVersion.Of(path);
        if (keepBackup)
        {
            string backupPath = UniqueBackup(path, reserved);
            reserved.Add(PathIdentity.Of(backupPath));
            try
            {
                BeforeBackup?.Invoke(path);
                error = NativeFile.Rename(old, backupPath); // refuses if that name was taken meanwhile
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = -1;
            }
            if (error == 0)
            {
                journal.Complete();
                return new WriteOutcome(path, true, $"written, the old file kept as {Path.GetFileName(backupPath)}", version) { Backup = NativeFile.FinalPath(old) ?? backupPath };
            }
            string why = error == NativeFile.AlreadyExists || File.Exists(backupPath) ? $"{Path.GetFileName(backupPath)} appeared just before it was moved there" : $"Windows error {error}";
            string kept = $"written; the old file is kept at {recovery} ({why})";
            journal.Finish(kept);
            return new WriteOutcome(path, true, kept, version) { Recovery = recovery };
        }
        error = NativeFile.DeleteOnClose(old); // deleted when the lock is released
        if (error == 0)
        {
            journal.Complete();
            return new WriteOutcome(path, true, "written", version);
        }
        string left = $"written; the old file couldn't be deleted (Windows error {error}) and is at {recovery}";
        journal.Finish(left);
        return new WriteOutcome(path, true, left, version) { Recovery = recovery };
    }

    /// <summary>
    /// What journals beside <paramref name="target"/> say an interrupted or failed write left behind: one message each,
    /// for the review to show. Empty when there are none.
    /// </summary>
    public static IReadOnlyList<string> Interrupted(string target) => Journal.Read(target);

    private static void Delete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Every file and folder one write creates, so a failure before the first replacement removes them all.</summary>
    private sealed class Attempt
    {
        private readonly List<string> files = [], folders = [];

        public void CreateFolder(string folder)
        {
            var missing = new List<string>();
            for (string? f = folder; f is not null && !Directory.Exists(f); f = Path.GetDirectoryName(f)) missing.Add(f);
            Directory.CreateDirectory(folder);
            folders.AddRange(missing); // deepest first
        }

        /// <summary>A staging file created exclusively; only a name collision is retried, and a failed write deletes it.</summary>
        public string Stage(string folder, string name, byte[] bytes)
        {
            for (int attempt = 0; ; attempt++)
            {
                string path = Path.Combine(folder, $"~{name}.dittohopper-{Guid.NewGuid():N}.tmp");
                FileStream stream;
                try
                {
                    stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }
                catch (IOException ex) when (Taken(ex) && attempt < 8)
                {
                    continue; // that name is taken: another random one
                }
                files.Add(path);
                using (stream)
                {
                    StagingCreated?.Invoke(path);
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                return path;
            }
        }

        /// <summary>A file this attempt made (a journal), removed by <see cref="Undo"/>.</summary>
        public void Made(string path) => files.Add(path);

        public void Undo()
        {
            foreach (string f in files) Delete(f);
            foreach (string folder in folders)
            {
                try { if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        private static bool Taken(IOException ex) => (ex.HResult & 0xFFFF) is NativeFile.FileExists or NativeFile.AlreadyExists;
    }

    /// <summary>
    /// One target's progress, kept beside it while a write runs: what was staged, where the old file went, whether the new
    /// one is in. Deleted when the file's write ends cleanly; kept, with a note, when it leaves a file behind, and left as
    /// it was when the write is interrupted.
    /// </summary>
    private sealed class Journal
    {
        private const string Pattern = ".dittohopper-journal-";
        private readonly FileStream stream;
        private readonly string path;
        private readonly Dictionary<string, object?> fields;

        private Journal(FileStream stream, string path, Dictionary<string, object?> fields)
        {
            this.stream = stream;
            this.path = path;
            this.fields = fields;
        }

        private static string Prefix(string target) => $"~{Path.GetFileNameWithoutExtension(target)}{Pattern}";

        public static Journal Create(string target, string batch, string staged, IReadOnlyList<string> all, Attempt attempt)
        {
            string file = Path.Combine(Path.GetDirectoryName(target)!, $"{Prefix(target)}{batch}.json");
            var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            attempt.Made(file);
            var journal = new Journal(stream, file, new()
            {
                ["journal"] = 1,
                ["started"] = DateTime.UtcNow.ToString("o"),
                ["target"] = target,
                ["staged"] = staged,
                ["files"] = all,
                ["state"] = "staged",
            });
            journal.Save();
            return journal;
        }

        public void Update(string state, string? recovery = null)
        {
            fields["state"] = state;
            if (recovery is not null) fields["recovery"] = recovery;
            Save();
        }

        /// <summary>Ends this file's part, keeping the journal when it left something behind (<paramref name="note"/>).</summary>
        public void Finish(string? note)
        {
            if (note is null)
            {
                Delete();
                return;
            }
            fields["state"] = "ended";
            fields["note"] = note;
            Save();
            stream.Dispose();
        }

        public void Close() => stream.Dispose();

        /// <summary>This file's write ended cleanly; its journal goes when the whole write ends (until then it says so).</summary>
        public bool Completed { get; private set; }

        public void Complete()
        {
            fields["state"] = "done";
            Save();
            Completed = true;
        }

        public void Delete()
        {
            stream.Dispose();
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private void Save()
        {
            if (!stream.CanWrite) return;
            stream.SetLength(0);
            JsonSerializer.Serialize(stream, fields);
            stream.Flush(flushToDisk: true);
        }

        /// <summary>Deletes earlier journals beside <paramref name="target"/> (a later write of it succeeded).</summary>
        public static void Clear(string target, Journal? except)
        {
            foreach (string file in Find(target))
                if (except is null || !PathIdentity.Comparer.Equals(file, except.path)) TryDelete(file);
        }

        private static IEnumerable<string> Find(string target)
        {
            string folder = Path.GetDirectoryName(target)!;
            if (!Directory.Exists(folder)) return [];
            return Directory.EnumerateFiles(folder, Prefix(target) + "*.json");
        }

        private static void TryDelete(string file)
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public static IReadOnlyList<string> Read(string target)
        {
            var messages = new List<string>();
            foreach (string file in Find(target))
            {
                JsonElement root;
                try
                {
                    using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    root = JsonDocument.Parse(s).RootElement.Clone();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    messages.Add($"an earlier write left {Path.GetFileName(file)} beside it, and it can't be read: check the files, then delete it");
                    continue;
                }
                string Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                string when = DateTime.TryParse(Text("started"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "earlier";
                string staged = Text("staged"), recovery = Text("recovery");
                var parts = new List<string>();
                switch (Text("state"))
                {
                    case "staged":
                        parts.Add("it stopped before this file was replaced: the file here is as it was");
                        break;
                    case "aside":
                        parts.Add("it stopped while replacing this file" + (File.Exists(target) ? "" : ": the file here is missing"));
                        break;
                    case "written" or "done":
                        parts.Add("it replaced this file");
                        break;
                    default:
                        parts.Add(Text("note"));
                        break;
                }
                if (recovery.Length > 0 && File.Exists(recovery)) parts.Add($"the original file is at {recovery}");
                if (staged.Length > 0 && File.Exists(staged)) parts.Add($"the new file is at {staged}");
                int others = root.TryGetProperty("files", out var all) && all.ValueKind == JsonValueKind.Array ? all.GetArrayLength() - 1 : 0;
                string batch = others > 0 ? $" (it was writing {Describe.Plural(others + 1, "file")})" : "";
                messages.Add($"an earlier write ({when}){batch} didn't end cleanly: {string.Join("; ", parts)}. Check the files, then delete {Path.GetFileName(file)} to clear this note");
            }
            return messages;
        }
    }
}
