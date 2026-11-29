using System.Security.AccessControl;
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

    /// <summary>Test hooks: before the old file's security is copied (with the target); before each journal update (with the state).</summary>
    internal static Action<string>? BeforeSecurity, JournalWrite;

    /// <summary>Test hook: just after an old file is moved aside (with the target).</summary>
    internal static Action<string>? AfterAside;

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
        var staged = new Staged?[n];
        var locks = new SafeFileHandle?[n];
        var journals = new Journal?[n];
        var notes = new string?[n];
        bool Published() => staged.Any(s => s is { Published: true });
        try
        {
            try
            {
                for (int i = 0; i < n; i++)
                {
                    byte[] bytes = ModelWriter.Bytes(jobs[i].Model, version);
                    string folder = Path.GetDirectoryName(jobs[i].Path)!;
                    attempt.CreateFolder(folder);
                    staged[i] = attempt.Stage(folder, Path.GetFileNameWithoutExtension(jobs[i].Path), bytes);
                    reserved.Add(PathIdentity.Of(staged[i]!.Path));
                    AfterTemp?.Invoke(jobs[i].Path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException)
            {
                attempt.Undo();
                return [.. jobs.Select(j => NotWritten(j.Path, $"a staging file could not be written ({ex.Message.TrimEnd('.')}); no file was changed"))];
            }
            foreach (var job in jobs) AfterStaging?.Invoke(job.Path);

            // Every target checked again and, if it exists, locked for the whole write: from here on, the file replaced is
            // the one verified, and nobody else can open it.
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
                // The old file's data streams and access rules go onto the new one, through both handles, or it isn't replaced.
                if (why is null && locks[i] is { } original) why = KeepFromOriginal(job.Path, original, staged[i]!.Handle, out notes[i]);
                if (why is not null) outcomes[i] = NotWritten(job.Path, why);
            }
            if (outcomes.Any(o => o is not null))
            {
                attempt.Undo();
                return Stopped(jobs, outcomes);
            }

            try
            {
                for (int i = 0; i < n; i++)
                {
                    string folder = Path.GetDirectoryName(jobs[i].Path)!;
                    // A folder's journal names only that folder's files, by leaf name.
                    var here = jobs.Where(j => PathIdentity.Comparer.Equals(Path.GetDirectoryName(j.Path), folder)).Select(j => Path.GetFileName(j.Path)).ToList();
                    journals[i] = Journal.Create(jobs[i].Path, staged[i]!.Path, here, placeholder: locks[i] is null);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                foreach (var j in journals) j?.TryDelete();
                attempt.Undo();
                return [.. jobs.Select(j => NotWritten(j.Path, $"its progress journal could not be written ({ex.Message.TrimEnd('.')}); no file was changed"))];
            }

            // Every absent target is reserved: an empty placeholder created there (never over a file) and held with no sharing
            // until its new file replaces it, so a concurrent save to it fails for the other program instead of being lost.
            // A file that appeared there since the review is a conflict now, and still stops the whole write.
            for (int i = 0; i < n; i++)
            {
                if (locks[i] is not null) continue;
                if (attempt.Reserve(jobs[i].Path) is { } refused) outcomes[i] = NotWritten(jobs[i].Path, refused);
            }
            if (outcomes.Any(o => o is not null))
            {
                foreach (var j in journals) j?.TryDelete();
                attempt.Undo();
                return Stopped(jobs, outcomes);
            }

            for (int i = 0; i < n; i++)
            {
                try
                {
                    outcomes[i] = Commit(jobs[i], staged[i]!, locks[i], attempt.Placeholder(jobs[i].Path), backup, reserved, journals[i]!);
                }
                catch (Exception ex) when (ex is not Interruption)
                {
                    // Commit answers for every failure it knows; this is the last word for one it doesn't.
                    outcomes[i] = NotWritten(jobs[i].Path, $"an unexpected error ({ex.Message.TrimEnd('.')}); {Where(jobs[i].Path, staged[i]!, locks[i])}");
                }
                if (outcomes[i]!.Written)
                {
                    if (notes[i] is { } note) outcomes[i] = outcomes[i]! with { Message = $"{outcomes[i]!.Message}; {note}" };
                    continue;
                }
                string stopped = Path.GetFileName(jobs[i].Path);
                for (int k = i + 1; k < n; k++)
                {
                    staged[k]!.Discard();
                    attempt.Release(jobs[k].Path);
                    journals[k]!.TryDelete();
                    outcomes[k] = NotWritten(jobs[k].Path, $"the write stopped at {stopped}, so this file was not written; it is untouched");
                }
                break;
            }
            // The write ended: the journals of files written cleanly go; those that left a file behind stay.
            foreach (var j in journals) if (j is { Completed: true }) j.TryDelete();
        }
        catch (Exception ex) when (ex is not Interruption)
        {
            // Anything else, anywhere: an outcome for every file, and every staging file and placeholder removed. Before the
            // first replacement nothing was changed; after it, each file not yet answered says where it is.
            bool published = Published();
            if (!published)
            {
                foreach (var j in journals) j?.TryDelete();
                attempt.Undo();
            }
            for (int i = 0; i < n; i++)
            {
                if (outcomes[i] is not null && published) continue;
                outcomes[i] = NotWritten(jobs[i].Path, $"an unexpected error ({ex.Message.TrimEnd('.')}); " + (published
                    ? (staged[i] is { } s ? Where(jobs[i].Path, s, locks[i]) : "it is untouched")
                    : "no file was changed"));
                if (published) { staged[i]?.Discard(); attempt.Release(jobs[i].Path); }
            }
        }
        finally
        {
            foreach (var h in locks) h?.Dispose(); // closes, and deletes an old file marked for deletion
            foreach (var s in staged) s?.Handle.Dispose(); // a published file is the target now; a discarded one is deleted
            attempt.CloseAll(); // placeholders still held (a crash leaves them, as their journals say)
            foreach (var j in journals) j?.Close(); // an interrupted write leaves its journals as they were
        }
        // A file written over an earlier interrupted write: that write's journal is answered.
        for (int i = 0; i < n; i++)
            if (outcomes[i] is { Written: true, Recovery: null }) Journal.Clear(jobs[i].Path);
        return [.. outcomes.Select((o, i) => o ?? NotWritten(jobs[i].Path, "not written"))];
    }

    private static WriteOutcome NotWritten(string path, string why) => new(path, false, "not written: " + why);

    private static WriteOutcome[] Stopped(IReadOnlyList<WriteJob> jobs, WriteOutcome?[] outcomes)
    {
        string first = Path.GetFileName(jobs[Array.FindIndex(outcomes, o => o is not null)].Path);
        return [.. jobs.Select((j, i) => outcomes[i] ?? NotWritten(j.Path,
            $"{first} can't be written, and a write is all or nothing until its first file is replaced; no file was changed"))];
    }

    /// <summary>Where a file's pieces are, read from the disk, for an outcome no step could describe.</summary>
    private static string Where(string path, Staged staged, SafeFileHandle? old)
    {
        var parts = new List<string> { File.Exists(path) ? "a file is at the target" : "the target is missing" };
        if (old is not null && NativeFile.FinalPath(old) is { } at && !PathIdentity.Comparer.Equals(at, path)) parts.Add($"the original file is at {at}");
        if (!staged.Published && File.Exists(staged.Path)) parts.Add($"the new file is at {staged.Path}");
        return string.Join("; ", parts);
    }

    /// <summary>
    /// Copies what the old file carries besides its content onto the staged one, through both handles: its named data
    /// streams (<c>:Zone.Identifier</c> included: the new file keeps the original's mark, never gains one) and its security
    /// (owner where permitted, and access rules, which must come out exactly the same). Null when done; otherwise why the
    /// file can't be replaced. <paramref name="note"/> says what was kept only in part (the owner).
    /// </summary>
    private static string? KeepFromOriginal(string path, SafeFileHandle original, SafeFileHandle staged, out string? note)
    {
        note = null;
        if (NativeFile.Streams(original) is not { } streams) return "its alternate data streams can't be listed, so they couldn't be kept";
        foreach (string stream in streams)
        {
            try
            {
                NativeFile.WriteStream(staged, stream, NativeFile.ReadStream(original, stream));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"its data stream {stream} can't be copied to the new file ({ex.Message.TrimEnd('.')})";
            }
        }
        try
        {
            BeforeSecurity?.Invoke(path);
            using var from = new FileStream(new SafeFileHandle(original.DangerousGetHandle(), ownsHandle: false), FileAccess.Read);
            using var to = new FileStream(new SafeFileHandle(staged.DangerousGetHandle(), ownsHandle: false), FileAccess.ReadWrite);
            var security = from.GetAccessControl();
            var sections = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
            // A FileSecurity persists only sections marked modified: build one from the original's descriptor, so all of it is written.
            var copy = new FileSecurity();
            copy.SetSecurityDescriptorSddlForm(security.GetSecurityDescriptorSddlForm(sections), sections);
            try
            {
                to.SetAccessControl(copy);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.AccessControl.PrivilegeNotHeldException or InvalidOperationException)
            {
                // The owner (another user's) can't be set without a privilege: keep the access rules, and say so.
                var rules = new FileSecurity();
                rules.SetSecurityDescriptorSddlForm(security.GetSecurityDescriptorSddlForm(AccessControlSections.Access), AccessControlSections.Access);
                to.SetAccessControl(rules);
                note = "its owner couldn't be kept (the new file is yours); its access rules were";
            }
            string want = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            string got = to.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            if (want != got) return "its access rules couldn't be kept exactly on the new file, so it isn't replaced (a write must not change who can open it)";
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or System.Security.AccessControl.PrivilegeNotHeldException)
        {
            return $"its access rules can't be copied to the new file ({ex.Message.TrimEnd('.')}), so it isn't replaced (a write must not change who can open it)";
        }
    }

    /// <summary>
    /// Writes one file, never overwriting one, with the journal written ahead of each step that moves a file:
    /// <list type="number">
    /// <item>An existing target's recovery name is recorded (and flushed) before its old file is renamed there, through
    /// the handle that verified it; an absent target's placeholder is the commit's own, held since it was reserved.</item>
    /// <item>The staged file is renamed into place through its own handle (over the placeholder this commit holds, freed
    /// through its handle the moment before), never replacing anyone else's file.</item>
    /// <item>"Written" is recorded (and flushed); only then is the old file deleted or made the backup. If that record
    /// fails, the old file is kept at its recovery name and the outcome says so: a partial success, never a clean one.</item>
    /// </list>
    /// Any failure once the old file is aside puts it back or says exactly where it is.
    /// </summary>
    private static WriteOutcome Commit(WriteJob job, Staged staged, SafeFileHandle? old, SafeFileHandle? placeholder, bool keepBackup,
        HashSet<FileKey> reserved, Journal journal)
    {
        string path = job.Path;
        if (old is null)
        {
            int published = Publish(staged, path, placeholder, out string? fault);
            if (published != 0)
            {
                bool appeared = File.Exists(path) || Directory.Exists(path);
                bool discarded = staged.Discard();
                string message = (appeared ? "a file appeared there just before the write; it is untouched" : (fault ?? $"Windows error {published}") + "; nothing was written there")
                    + (discarded ? "" : $"; the new file is left at {staged.Path}");
                if (discarded) journal.TryDelete();
                else journal.TryFinish(message);
                return NotWritten(path, message);
            }
            journal.TryComplete();
            return new WriteOutcome(path, true, "written (new file)", staged.Version);
        }

        // The old file aside, through the handle that verified it, to a recovery name the journal names first (written
        // ahead and flushed): an interruption right after the move still leaves a journal saying where the original is.
        string? recovery = null;
        int error = 0;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            string candidate = Path.Combine(Path.GetDirectoryName(path)!, $"~{Path.GetFileNameWithoutExtension(path)}.dittohopper-old-{Guid.NewGuid():N}.tmp");
            try
            {
                journal.Update("moving-aside", recovery: candidate);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                staged.Discard();
                journal.TryDelete();
                return NotWritten(path, $"its progress journal couldn't be written ({ex.Message.TrimEnd('.')}); it is untouched");
            }
            error = NativeFile.Rename(old, candidate);
            if (error == 0) { recovery = candidate; break; }
            if (error != NativeFile.AlreadyExists) break;
        }
        if (recovery is null)
        {
            staged.Discard();
            journal.TryDelete();
            return NotWritten(path, $"the file couldn't be moved aside to be replaced (Windows error {error}); it is untouched");
        }
        AfterAside?.Invoke(path);
        recovery = NativeFile.FinalPath(old) ?? recovery; // where Windows says it is now
        reserved.Add(PathIdentity.Of(recovery));

        try
        {
            int published = Publish(staged, path, null, out string? fault);
            if (published != 0) throw new PublishFailed(published, fault);
        }
        catch (Exception ex) when (ex is not Interruption)
        {
            // Not replaced: put the original back if its name is free, or say exactly where it is.
            bool appeared = File.Exists(path) || Directory.Exists(path);
            bool back = !appeared && NativeFile.Rename(old, path) == 0;
            var state = new List<string>
            {
                back ? "the original file was put back" : appeared
                    ? $"a file appeared there just before the write and is untouched; the original file is kept at {recovery}"
                    : $"the original file is kept at {recovery}",
            };
            bool discarded = staged.Discard();
            state.Add(discarded ? "the new file was discarded" : $"the new file is left at {staged.Path}");
            string reason = ex switch
            {
                PublishFailed p when p.Error == NativeFile.AlreadyExists || appeared => "a file appeared at the target",
                PublishFailed p => p.Fault ?? $"Windows error {p.Error}",
                _ => ex.Message.TrimEnd('.'),
            };
            string message = $"{reason}; {string.Join("; ", state)}";
            if (back && discarded) journal.TryDelete();
            else journal.TryFinish(message);
            return NotWritten(path, message) with { Recovery = back ? null : recovery };
        }

        var version = staged.Version;
        // "Written" reaches the journal before the old file is touched again.
        try
        {
            journal.Update("written");
        }
        catch (Exception ex) when (ex is not Interruption)
        {
            string partly = $"written, but its progress journal couldn't be updated ({ex.Message.TrimEnd('.')}), so the old file is kept at {recovery}";
            journal.TryFinish(partly);
            return new WriteOutcome(path, true, partly, version) { Recovery = recovery };
        }
        if (keepBackup)
        {
            string backupPath = UniqueBackup(path, reserved);
            reserved.Add(PathIdentity.Of(backupPath));
            try
            {
                BeforeBackup?.Invoke(path);
                error = NativeFile.Rename(old, backupPath); // refuses if that name was taken meanwhile; the old file keeps its own security and streams
            }
            catch (Exception ex) when (ex is not Interruption)
            {
                error = -1;
            }
            if (error == 0)
            {
                journal.TryComplete();
                return new WriteOutcome(path, true, $"written, the old file kept as {Path.GetFileName(backupPath)}", version) { Backup = NativeFile.FinalPath(old) ?? backupPath };
            }
            string why = error == NativeFile.AlreadyExists || File.Exists(backupPath) ? $"{Path.GetFileName(backupPath)} appeared just before it was moved there" : $"Windows error {error}";
            string kept = $"written; the old file is kept at {recovery} ({why})";
            journal.TryFinish(kept);
            return new WriteOutcome(path, true, kept, version) { Recovery = recovery };
        }
        error = NativeFile.DeleteOnClose(old); // deleted when the lock is released
        if (error == 0)
        {
            journal.TryComplete();
            return new WriteOutcome(path, true, "written", version);
        }
        string left = $"written; the old file couldn't be deleted (Windows error {error}) and is at {recovery}";
        journal.TryFinish(left);
        return new WriteOutcome(path, true, left, version) { Recovery = recovery };
    }

    /// <summary>
    /// Renames the staged file into place through its own handle, never replacing anyone's file: over an absent target,
    /// the placeholder this commit holds is deleted through its handle the moment before. 0, or the Win32 error.
    /// </summary>
    private static int Publish(Staged staged, string path, SafeFileHandle? placeholder, out string? fault)
    {
        fault = null;
        try
        {
            BeforePublish?.Invoke(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            fault = ex.Message.TrimEnd('.');
            return -1;
        }
        if (placeholder is not null && !placeholder.IsClosed)
        {
            int freed = NativeFile.DeleteNow(placeholder);
            if (freed != 0)
            {
                fault = $"its placeholder couldn't be removed (Windows error {freed})";
                return freed;
            }
        }
        int error = NativeFile.Rename(staged.Handle, path);
        if (error == 0) staged.Published = true;
        return error;
    }

    private sealed class PublishFailed(int error, string? fault) : IOException(fault ?? $"Windows error {error}")
    {
        public int Error { get; } = error;
        public string? Fault { get; } = fault;
    }

    /// <summary>
    /// What journals beside <paramref name="target"/> say an interrupted or failed write left behind: one message each,
    /// for the review to show. A file named like a journal that isn't one for this target is noted and left alone. Never
    /// throws.
    /// </summary>
    public static IReadOnlyList<string> Interrupted(string target) => Journal.Read(target);

    /// <summary>A staging file, held by its handle from creation until the write ends: published or discarded through it.</summary>
    private sealed class Staged(string path, SafeFileHandle handle)
    {
        public string Path { get; } = path;
        public SafeFileHandle Handle { get; } = handle;
        public bool Published { get; set; }

        public FileVersion? Version => NativeFile.Query(Handle)?.Version;

        /// <summary>Marks it to be deleted when its handle closes (never by path). True when it will be gone.</summary>
        public bool Discard() => Published || Handle.IsClosed ? !Published : NativeFile.DeleteOnClose(Handle) == 0;
    }

    /// <summary>Every file and folder one write creates, so a failure before the first replacement removes them all.</summary>
    private sealed class Attempt
    {
        private readonly List<Staged> files = [];
        private readonly List<string> folders = [];
        private readonly Dictionary<string, SafeFileHandle> placeholders = new(PathIdentity.Comparer);

        /// <summary>
        /// Reserves an absent target: an empty placeholder created there (never over a file) and held with no sharing until
        /// its new file replaces it. Null when reserved; otherwise why not.
        /// </summary>
        public string? Reserve(string path)
        {
            var h = NativeFile.CreateExclusive(path, out int error);
            if (h.IsInvalid)
            {
                h.Dispose();
                return error is NativeFile.FileExists or NativeFile.AlreadyExists or 5 && (File.Exists(path) || Directory.Exists(path))
                    ? "a file appeared there since this review; review again"
                    : $"it couldn't be reserved (Windows error {error})";
            }
            placeholders[path] = h;
            return null;
        }

        public SafeFileHandle? Placeholder(string path) => placeholders.TryGetValue(path, out var h) ? h : null;

        /// <summary>Removes a placeholder that won't be used, through its handle.</summary>
        public void Release(string path)
        {
            if (!placeholders.Remove(path, out var h)) return;
            if (!h.IsClosed) NativeFile.DeleteOnClose(h);
            h.Dispose();
        }

        /// <summary>Closes what is still held (a placeholder an interrupted write leaves, as its journal says).</summary>
        public void CloseAll()
        {
            foreach (var h in placeholders.Values) h.Dispose();
        }

        public void CreateFolder(string folder)
        {
            var missing = new List<string>();
            for (string? f = folder; f is not null && !Directory.Exists(f); f = System.IO.Path.GetDirectoryName(f)) missing.Add(f);
            Directory.CreateDirectory(folder);
            folders.AddRange(missing); // deepest first
        }

        /// <summary>
        /// A staging file created exclusively and held by its handle; only a name collision is retried, and a failed write
        /// discards it through that handle.
        /// </summary>
        public Staged Stage(string folder, string name, byte[] bytes)
        {
            for (int attempt = 0; ; attempt++)
            {
                string path = System.IO.Path.Combine(folder, $"~{name}.dittohopper-{Guid.NewGuid():N}.tmp");
                var handle = NativeFile.CreateExclusive(path, out int error);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    if (error is NativeFile.FileExists or NativeFile.AlreadyExists && attempt < 8) continue; // that name is taken: another random one
                    throw new IOException($"{System.IO.Path.GetFileName(path)} couldn't be created (Windows error {error})");
                }
                var staged = new Staged(path, handle);
                files.Add(staged);
                StagingCreated?.Invoke(path);
                RandomAccess.Write(handle, bytes, 0);
                if (!NativeFile.Flush(handle)) throw new IOException($"{System.IO.Path.GetFileName(path)} couldn't be flushed to disk");
                return staged;
            }
        }

        public void Undo()
        {
            foreach (var s in files)
            {
                s.Discard();
                s.Handle.Dispose();
            }
            foreach (string path in placeholders.Keys.ToList()) Release(path);
            foreach (string folder in folders)
            {
                try { if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// One target's progress, kept beside it while a write runs: what was staged, where the old file went, whether the new
    /// one is in. Named <c>~name.dittohopper-journal-&lt;guid&gt;.json</c>, it holds a magic field, a schema version and the
    /// target's leaf name, and names only files in its own folder. Deleted when the file's write ends cleanly; kept, with a
    /// note, when it leaves a file behind, and left as it was when the write is interrupted. Only a journal verified to be
    /// DittoHopper's, for this exact target, is ever deleted, through the handle it was verified by.
    /// </summary>
    private sealed class Journal
    {
        private const string Pattern = ".dittohopper-journal-", Magic = "DittoHopper write journal";
        private const int Schema = 2;
        private readonly SafeFileHandle handle;
        private readonly Dictionary<string, object?> fields;

        private Journal(SafeFileHandle handle, Dictionary<string, object?> fields)
        {
            this.handle = handle;
            this.fields = fields;
        }

        /// <summary>The last update reached the disk.</summary>
        public bool Healthy { get; private set; } = true;

        /// <summary>This file's write ended cleanly; its journal goes when the whole write ends (until then it says so).</summary>
        public bool Completed { get; private set; }

        private static string Prefix(string target) => $"~{System.IO.Path.GetFileNameWithoutExtension(target)}{Pattern}";

        public static Journal Create(string target, string staged, IReadOnlyList<string> here, bool placeholder)
        {
            string file = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(target)!, $"{Prefix(target)}{Guid.NewGuid():N}.json");
            var handle = NativeFile.CreateExclusive(file, out int error);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                throw new IOException($"{System.IO.Path.GetFileName(file)} couldn't be created (Windows error {error})");
            }
            var journal = new Journal(handle, new()
            {
                ["magic"] = Magic,
                ["schema"] = Schema,
                ["started"] = DateTime.UtcNow.ToString("o"),
                ["target"] = System.IO.Path.GetFileName(target),
                ["staged"] = System.IO.Path.GetFileName(staged),
                ["files"] = here,
                ["placeholder"] = placeholder,
                ["state"] = "staged",
            });
            try
            {
                journal.Update("staged");
            }
            catch
            {
                journal.TryDelete();
                throw;
            }
            return journal;
        }

        /// <summary>Records progress; throws when it can't reach the disk (the write then puts the original back).</summary>
        public void Update(string state, string? recovery = null)
        {
            fields["state"] = state;
            if (recovery is not null) fields["recovery"] = System.IO.Path.GetFileName(recovery);
            Healthy = false;
            JournalWrite?.Invoke(state);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(fields);
            RandomAccess.SetLength(handle, 0);
            RandomAccess.Write(handle, bytes, 0);
            if (!NativeFile.Flush(handle)) throw new IOException("the journal couldn't be flushed to disk");
            Healthy = true;
        }

        public void TryComplete()
        {
            try { Update("done"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Completed = true;
        }

        /// <summary>Ends this file's part, keeping the journal with a note (it left something behind).</summary>
        public void TryFinish(string note)
        {
            fields["note"] = note;
            try { Update("ended"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Close();
        }

        public void Close() => handle.Dispose();

        /// <summary>Deletes this journal through its own handle.</summary>
        public void TryDelete()
        {
            if (!handle.IsClosed) NativeFile.DeleteOnClose(handle);
            handle.Dispose();
        }

        /// <summary>The journals beside <paramref name="target"/> that are verifiably DittoHopper's for it: each deleted through the handle it was read by.</summary>
        public static void Clear(string target)
        {
            foreach (string file in Find(target))
            {
                using var h = NativeFile.OpenExclusive(file, out _);
                if (h.IsInvalid || Parse(h, target) is not JsonElement) continue;
                NativeFile.DeleteOnClose(h);
            }
        }

        /// <summary>Journal files beside <paramref name="target"/>: named exactly <c>~name.dittohopper-journal-&lt;32 hex digits&gt;.json</c>.</summary>
        private static IEnumerable<string> Find(string target)
        {
            string folder = System.IO.Path.GetDirectoryName(target)!;
            string prefix = Prefix(target);
            try
            {
                return Directory.Exists(folder)
                    ? [.. Directory.EnumerateFiles(folder, prefix + "*.json").Where(f => System.IO.Path.GetFileName(f) is { } leaf
                        && leaf.Length == prefix.Length + 32 + 5 && leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && Guid.TryParseExact(leaf.AsSpan(prefix.Length, 32), "N", out _) && leaf.EndsWith(".json", StringComparison.OrdinalIgnoreCase))]
                    : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }

        /// <summary>The journal's content when it is a DittoHopper journal (magic, schema) for exactly this target; else null.</summary>
        private static JsonElement? Parse(SafeFileHandle h, string target)
        {
            try
            {
                long length = RandomAccess.GetLength(h);
                if (length is <= 0 or > 1 << 20) return null;
                var bytes = new byte[length];
                if (RandomAccess.Read(h, bytes, 0) != length) return null;
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                if (!root.TryGetProperty("magic", out var magic) || magic.ValueKind != JsonValueKind.String || magic.GetString() != Magic) return null;
                if (!root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int s) || s != Schema) return null;
                if (!root.TryGetProperty("target", out var t) || t.ValueKind != JsonValueKind.String
                    || !string.Equals(t.GetString(), System.IO.Path.GetFileName(target), StringComparison.OrdinalIgnoreCase)) return null;
                return root.Clone();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }

        public static IReadOnlyList<string> Read(string target)
        {
            var messages = new List<string>();
            string folder = System.IO.Path.GetDirectoryName(target)!;
            foreach (string file in Find(target))
            {
                JsonElement? parsed = null;
                try
                {
                    using var h = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    parsed = Parse(h, target);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (parsed is not { } root)
                {
                    messages.Add($"{System.IO.Path.GetFileName(file)} beside it is named like a DittoHopper write journal but isn't one for this file: it is left alone");
                    continue;
                }
                string Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                string Here(string leaf) => leaf.Length == 0 || leaf.IndexOfAny(['\\', '/', ':']) >= 0 ? "" : System.IO.Path.Combine(folder, leaf);
                string when = DateTime.TryParse(Text("started"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "earlier";
                string staged = Here(Text("staged")), recovery = Here(Text("recovery"));
                var parts = new List<string>();
                bool placeholder = root.TryGetProperty("placeholder", out var ph) && ph.ValueKind == JsonValueKind.True;
                switch (Text("state"))
                {
                    case "staged" when placeholder:
                        parts.Add(new FileInfo(target) is { Exists: true, Length: 0 }
                            ? "it stopped before writing this file: the empty file here is the placeholder it reserved the name with; delete it"
                            : "it stopped before writing this file");
                        break;
                    case "staged":
                        parts.Add("it stopped before this file was replaced: the file here is as it was");
                        break;
                    case "moving-aside":
                        parts.Add(recovery.Length > 0 && File.Exists(recovery)
                            ? "it stopped just after moving this file aside" + (File.Exists(target) ? "" : ": the file here is missing")
                            : "it stopped as it was about to move this file aside: the file here is as it was");
                        break;
                    case "aside":
                        parts.Add("it stopped while replacing this file" + (File.Exists(target) ? "" : ": the file here is missing"));
                        break;
                    case "written" or "done":
                        parts.Add("it replaced this file");
                        break;
                    default:
                        if (Text("note") is { Length: > 0 } note) parts.Add(note);
                        break;
                }
                if (recovery.Length > 0 && File.Exists(recovery)) parts.Add($"the original file is at {recovery}");
                if (staged.Length > 0 && File.Exists(staged)) parts.Add($"the new file is at {staged}");
                int count = root.TryGetProperty("files", out var all) && all.ValueKind == JsonValueKind.Array ? all.GetArrayLength() : 1;
                string batch = count > 1 ? $" (it was writing {Describe.Plural(count, "file")} in this folder)" : "";
                messages.Add($"an earlier write ({when}){batch} didn't end cleanly: {string.Join("; ", parts)}. Check the files, then delete {System.IO.Path.GetFileName(file)} to clear this note");
            }
            return messages;
        }
    }
}

/// <summary>
/// Test-only: stands for the process stopping (a crash, a power cut) at a hook. The write never catches it, so whatever it
/// had done stays on disk as it was, journals included.
/// </summary>
internal sealed class Interruption(string message) : Exception(message);
