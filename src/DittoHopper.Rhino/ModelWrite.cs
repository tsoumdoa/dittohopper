using System.Security.AccessControl;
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
/// Write Model's write. No step ever overwrites a file that isn't the write's own, and the file replaced is exactly the
/// one the review saw. For a target <c>X.3dm</c>, the write's side files have fixed names, and what is on disk is the whole
/// record of how far a write got (there is no journal):
/// <list type="bullet">
/// <item><c>X.3dm.dittohopper-staging</c>: the new file, before it is renamed into place;</item>
/// <item><c>X.3dm.dittohopper-original</c>: the file that was there, moved aside while the new one goes in;</item>
/// <item>an absent target's placeholder: prepared as <c>X.3dm.dittohopper-placeholder</c> (the marker written and flushed),
/// then renamed to <c>X.3dm</c> itself, holding exactly <see cref="Marker"/> (a file is a placeholder only when its content
/// is exactly that, the leaf name compared without case).</item>
/// </list>
/// The steps:
/// <list type="number">
/// <item>Every target is checked: unchanged on disk since the review (its version, or still absent), not open in Rhino, no
/// Rhino lock file beside it, not held by another program, and no side file of an earlier write beside it
/// (<see cref="Interrupted"/>; <see cref="CleanUp"/> resolves what is safe to).</item>
/// <item>Each file's bytes go to its staging file, created exclusively and held by its handle until the write ends.</item>
/// <item>Every target is checked again: each existing one is opened so nobody else can open, change or move it until the
/// write ends, its version read through that handle, and its access rules and streams copied onto its staged file; each
/// absent one is reserved with a placeholder, created exclusively, filled with the marker, flushed and held the same way.
/// Until here the write is all or nothing: any failure deletes every staging file and placeholder, through their handles.</item>
/// <item>File by file: the original is renamed through its handle to its <c>-original</c> name (never over a file); the
/// staged file is renamed into place through its handle (over the write's own placeholder, freed through its handle the
/// moment before, or into a free name), never over anyone's file; then the original is deleted (no Backup) or renamed to
/// a backup name that overwrites nothing. A failure in this process puts the original back when its name is free and
/// says where every file is; the write stops there.</item>
/// </list>
/// A crash at any step leaves side files whose presence says where it stopped. Nothing is ever deleted by Clean up: it
/// moves those side files into <see cref="RecoveredFolder"/> beside the target. A folder the write created and left empty
/// is removed again. Use on Rhino's UI thread, never during a solution.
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

    /// <summary>Test hook: before the old file's security is copied (with the target).</summary>
    internal static Action<string>? BeforeSecurity;

    /// <summary>Test hooks: just after an old file is moved aside; just before a prepared placeholder is renamed into place (with the target).</summary>
    internal static Action<string>? AfterAside, BeforeReserve;

    /// <summary>Test hooks: just before a missing folder level is created; just before a folder the write made is removed (with the folder).</summary>
    internal static Action<string>? BeforeFolderCreate, BeforeFolderRemove;

    /// <summary>Test hook: just after a folder level is created (and held), with the folder.</summary>
    internal static Action<string>? AfterFolderCreate;

    /// <summary>Test hook: just after an absent target's placeholder is created, before its marker is written (with the target): a throw is a full disk.</summary>
    internal static Action<string>? PlaceholderCreated;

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
        // (Only before this write makes side files of its own: the first check.)
        if (held && Interrupted(job.Path) is { } left) return $"an earlier write left files here, so it isn't written until they are resolved: {left.Message}";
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

        // Names the write will use: never a target, a planned file, a side file or another backup.
        var reserved = new HashSet<FileKey>(jobs.SelectMany(j => new[] { j.Path, StagingPath(j.Path), OriginalPath(j.Path), PlaceholderPath(j.Path) })
            .Concat(planned ?? []).Select(PathIdentity.Of));
        var attempt = new Attempt();
        var staged = new Staged?[n];
        var locks = new SafeFileHandle?[n];
        var notes = new string?[n];
        bool Published() => staged.Any(s => s is { Published: true });
        bool interrupted = false;
        try
        {
            try
            {
                for (int i = 0; i < n; i++)
                {
                    byte[] bytes = ModelWriter.Bytes(jobs[i].Model, version);
                    attempt.CreateFolder(Path.GetDirectoryName(jobs[i].Path)!);
                    staged[i] = attempt.Stage(jobs[i].Path, bytes);
                    AfterTemp?.Invoke(jobs[i].Path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException)
            {
                attempt.Undo();
                return [.. jobs.Select(j => NotWritten(j.Path, $"a staging file could not be written ({ex.Message.TrimEnd('.')}); no file was changed{attempt.LeftNote}"))];
            }
            foreach (var job in jobs) AfterStaging?.Invoke(job.Path);

            // Every target checked again and held for the whole write: an existing one locked (the file replaced is the one
            // verified), an absent one reserved with the write's own placeholder. A save to any of them now fails for the
            // other program instead of being lost, so the write stays all or nothing until its first replacement.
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
                // The old file's data streams and access rules go onto the new one, through both handles, or it isn't replaced.
                if (why is null && locks[i] is { } original) why = KeepFromOriginal(job.Path, original, staged[i]!.Handle, out notes[i]);
                if (why is not null) outcomes[i] = NotWritten(job.Path, why);
            }
            for (int i = 0; i < n && !outcomes.Any(o => o is not null); i++)
                if (locks[i] is null && attempt.Reserve(jobs[i].Path) is { } refused) outcomes[i] = NotWritten(jobs[i].Path, refused);
            if (outcomes.Any(o => o is not null))
            {
                attempt.Undo();
                return Stopped(jobs, outcomes, attempt.LeftNote);
            }

            for (int i = 0; i < n; i++)
            {
                try
                {
                    outcomes[i] = Commit(jobs[i], staged[i]!, locks[i], attempt, backup, reserved);
                }
                catch (Exception ex) when (ex is not Interruption)
                {
                    // Commit answers for every failure it knows; this is the last word for one it doesn't. Whatever it was,
                    // this row's staging file and placeholder go through the normal path (their handles) before saying where
                    // things are.
                    string kept = attempt.Abandon(jobs[i].Path, staged[i]);
                    outcomes[i] = NotWritten(jobs[i].Path, $"an unexpected error ({ex.Message.TrimEnd('.')}); {Where(jobs[i].Path, staged[i]!, locks[i])}{kept}");
                }
                if (outcomes[i]!.Written)
                {
                    if (notes[i] is { } note) outcomes[i] = outcomes[i]! with { Message = $"{outcomes[i]!.Message}; {note}" };
                    continue;
                }
                string stopped = Path.GetFileName(jobs[i].Path);
                for (int k = i + 1; k < n; k++)
                {
                    // Its staging file and reservation removed through their handles; what Windows refused is named, with
                    // where it is, and the file is never called untouched then (round 8, item 4).
                    string kept = attempt.Abandon(jobs[k].Path, staged[k]);
                    outcomes[k] = NotWritten(jobs[k].Path, $"the write stopped at {stopped}, so this file was not written; " + (kept == "" ? "it is untouched" : kept[2..]));
                }
                break;
            }
        }
        catch (Interruption)
        {
            interrupted = true; // a crash: everything stays as it is
            throw;
        }
        catch (Exception ex) when (ex is not Interruption)
        {
            // Anything else, anywhere: an outcome for every file, and every staging file and placeholder removed. Before the
            // first replacement nothing was changed; after it, each file not yet answered says where it is.
            bool published = Published();
            if (!published) attempt.Undo();
            for (int i = 0; i < n; i++)
            {
                if (outcomes[i] is not null && published) continue;
                string where = published ? (staged[i] is { } s ? Where(jobs[i].Path, s, locks[i]) : "it is untouched") : "no file was changed" + attempt.LeftNote;
                if (published && attempt.Abandon(jobs[i].Path, staged[i]) is { Length: > 0 } kept)
                    where = where == "it is untouched" ? kept[2..] : where + kept;
                outcomes[i] = NotWritten(jobs[i].Path, $"an unexpected error ({ex.Message.TrimEnd('.')}); {where}");
            }
        }
        finally
        {
            foreach (var h in locks) h?.Dispose(); // closes, and deletes an original marked for deletion
            foreach (var s in staged) s?.Handle.Dispose(); // a published file is the target now; a discarded one is deleted
            attempt.CloseAll(); // a crash leaves what is still held, which the next review reads
            try
            {
                if (!interrupted) attempt.RemoveEmptyFolders(); // a folder this write made that holds nothing goes again
            }
            finally
            {
                attempt.CloseFolders(); // always: no folder stays held, whatever the removal did
            }
        }
        return [.. outcomes.Select((o, i) => o ?? NotWritten(jobs[i].Path, "not written"))];
    }

    private static WriteOutcome NotWritten(string path, string why) => new(path, false, "not written: " + why);

    private static WriteOutcome[] Stopped(IReadOnlyList<WriteJob> jobs, WriteOutcome?[] outcomes, string left = "")
    {
        string first = Path.GetFileName(jobs[Array.FindIndex(outcomes, o => o is not null)].Path);
        return [.. jobs.Select((j, i) => outcomes[i] is { } o ? o with { Message = o.Message + left } : NotWritten(j.Path,
            $"{first} can't be written, and a write is all or nothing until its first file is replaced; no file was changed{left}"))];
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
    /// Writes one file, never over anyone's file: the original (locked by <paramref name="old"/>) is renamed to its
    /// <c>-original</c> name, the staged file renamed into place, and the original deleted or made the backup. Any failure
    /// in this process puts the original back when its name is free, or says exactly where it is.
    /// </summary>
    private static WriteOutcome Commit(WriteJob job, Staged staged, SafeFileHandle? old, Attempt attempt, bool keepBackup, HashSet<FileKey> reserved)
    {
        string path = job.Path;
        if (old is null)
        {
            int published = Publish(staged, path, attempt.Placeholder(path), out string? fault);
            if (published == 0) return new WriteOutcome(path, true, "written (new file)", staged.Version);
            int mark = attempt.Left.Count;
            bool ours = attempt.Release(path); // the placeholder, if this commit still holds it
            bool appeared = !ours && (File.Exists(path) || Directory.Exists(path));
            bool discarded = staged.Discard();
            return NotWritten(path, (appeared ? "a file appeared there just before the write; it is untouched" : (fault ?? $"Windows error {published}") + "; nothing was written there")
                + (discarded ? "" : $"; the new file is left at {staged.Path}") + attempt.LeftSince(mark));
        }

        // The original aside, through the handle that verified it, to its fixed name (never over a file).
        string recovery = OriginalPath(path);
        int error = NativeFile.Rename(old, recovery);
        if (error != 0)
        {
            staged.Discard();
            return NotWritten(path, error == NativeFile.AlreadyExists
                ? $"{Path.GetFileName(recovery)} appeared beside it, so it couldn't be moved aside; it is untouched"
                : $"the file couldn't be moved aside to be replaced (Windows error {error}); it is untouched");
        }
        try
        {
            AfterAside?.Invoke(path);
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
            return NotWritten(path, $"{reason}; {string.Join("; ", state)}") with { Recovery = back ? null : recovery };
        }

        var version = staged.Version;
        if (keepBackup)
        {
            string backupPath = UniqueBackup(path, reserved);
            reserved.Add(PathIdentity.Of(backupPath));
            try
            {
                BeforeBackup?.Invoke(path);
                error = NativeFile.Rename(old, backupPath); // refuses if that name was taken meanwhile; the original keeps its own security and streams
            }
            catch (Exception ex) when (ex is not Interruption)
            {
                error = -1;
            }
            if (error == 0)
                return new WriteOutcome(path, true, $"written, the old file kept as {Path.GetFileName(backupPath)}", version) { Backup = NativeFile.FinalPath(old) ?? backupPath };
            string why = error == NativeFile.AlreadyExists || File.Exists(backupPath) ? $"{Path.GetFileName(backupPath)} appeared just before it was moved there" : $"Windows error {error}";
            return new WriteOutcome(path, true, $"written; the old file is kept at {recovery} ({why}): keep or delete it yourself", version) { Recovery = recovery };
        }
        error = NativeFile.DeleteOnClose(old); // deleted when the lock is released
        if (error == 0) return new WriteOutcome(path, true, "written", version);
        return new WriteOutcome(path, true, $"written; the old file couldn't be deleted (Windows error {error}) and is at {recovery}: keep or delete it yourself", version) { Recovery = recovery };
    }

    /// <summary>
    /// Renames the staged file into place through its own handle, never over anyone's file: over an absent target, the
    /// placeholder this commit holds is deleted through its handle the moment before. 0, or the Win32 error.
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

    // ---- The side files: their names, what they say, and Clean up ----

    /// <summary>The staging file of a write to <paramref name="target"/>.</summary>
    public static string StagingPath(string target) => target + ".dittohopper-staging";

    /// <summary>Where a write to <paramref name="target"/> moves the file that was there while the new one goes in.</summary>
    public static string OriginalPath(string target) => target + ".dittohopper-original";

    /// <summary>Where a write prepares the placeholder for the absent <paramref name="target"/>, before renaming it into place.</summary>
    public static string PlaceholderPath(string target) => target + ".dittohopper-placeholder";

    /// <summary>The exact content of the placeholder a write reserves the absent <paramref name="target"/> with.</summary>
    public static byte[] Marker(string target) => System.Text.Encoding.UTF8.GetBytes($"DITTOHOPPER-PLACEHOLDER v1\n{Path.GetFileName(target)}\n");

    /// <summary>
    /// Whether <paramref name="content"/> is exactly the marker for <paramref name="target"/>: the first line exact, the leaf
    /// name compared without case (Windows names), the line breaks exact, nothing more.
    /// </summary>
    public static bool IsMarker(ReadOnlySpan<byte> content, string target)
    {
        var marker = Marker(target);
        if (content.Length != marker.Length) return false;
        string text = System.Text.Encoding.UTF8.GetString(content), expected = System.Text.Encoding.UTF8.GetString(marker);
        const string first = "DITTOHOPPER-PLACEHOLDER v1\n";
        return text.StartsWith(first, StringComparison.Ordinal) && text.EndsWith('\n')
            && string.Equals(text[first.Length..^1], expected[first.Length..^1], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="target"/> is a placeholder a write left: its content exactly <see cref="Marker"/>, nothing else.</summary>
    public static bool IsPlaceholder(string target)
    {
        try
        {
            var info = new FileInfo(target);
            return info.Exists && info.Length < 4096 && IsMarker(File.ReadAllBytes(target), target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>What an interrupted write left beside a target, read from the side files present, and whether Clean up can resolve it.</summary>
    public sealed record Leftover(string Message, bool CanCleanUp);

    /// <summary>
    /// What an earlier write left at <paramref name="target"/>, inferred from its side files, or null when there are none.
    /// While any is there, the target isn't written.
    /// </summary>
    public static Leftover? Interrupted(string target)
    {
        string staging = StagingPath(target), original = OriginalPath(target), prepared = PlaceholderPath(target);
        bool hasStaging = File.Exists(staging), hasOriginal = File.Exists(original), placeholder = IsPlaceholder(target);
        bool hasTarget = File.Exists(target), hasPrepared = File.Exists(prepared);
        if (!hasStaging && !hasOriginal && !placeholder && !hasPrepared) return null;
        var parts = new List<string>();
        bool clean = false;
        if (hasOriginal && !hasTarget)
        {
            parts.Add($"a previous write was interrupted; your original is at {Path.GetFileName(original)} beside it");
            clean = true;
        }
        else if (hasOriginal)
            parts.Add($"a previous write was interrupted after the new file was written; the previous version is at {Path.GetFileName(original)} beside it: keep or delete it yourself");
        if (placeholder)
        {
            parts.Add("a previous write was interrupted before writing; this is an empty DittoHopper placeholder");
            clean = true;
        }
        if (hasPrepared)
        {
            parts.Add($"a previous write was interrupted while reserving this name; it left {Path.GetFileName(prepared)} beside it");
            clean = true;
        }
        if (hasStaging)
        {
            parts.Add($"a previous write left its staging file, {Path.GetFileName(staging)}, beside it");
            clean = true;
        }
        return new Leftover(string.Join("; ", parts), clean);
    }

    /// <summary>The folder beside a target where Clean up moves what an interrupted write left: nothing is ever deleted.</summary>
    public const string RecoveredFolder = ".dittohopper-recovered";

    /// <summary>
    /// Resolves what an interrupted write left at <paramref name="target"/> that is safe to, and never deletes anything
    /// (coordinator decision, round 7): its staging file, its prepared placeholder and its placeholder are each moved into
    /// <see cref="RecoveredFolder"/> beside the target, to a free name there, through an exclusive handle on the file
    /// itself, opened first and (for the placeholder) verified to hold exactly the marker through that same handle, so
    /// the file moved is the one verified and another program's file is never moved. Where a move can't be done, the file
    /// stays where it is and the result says so. When the target is missing, the original is moved back without
    /// overwriting. It never moves an original beside an existing target: that is the user's to keep or delete. Says what
    /// it did, naming where each file went.
    /// </summary>
    public static string CleanUp(string target)
    {
        target = Path.GetFullPath(target);
        var done = new List<string>();
        // Before any recovery evidence moves: automatic writes to this target stop, whatever the definition says (round 10).
        if (LockAutoWrite(target) is { } unlocked) done.Add(unlocked);
        string staging = StagingPath(target), original = OriginalPath(target), prepared = PlaceholderPath(target);
        if (File.Exists(staging)) done.Add(MoveToRecovered(staging, "the staging file", null));
        if (File.Exists(prepared)) done.Add(MoveToRecovered(prepared, "the unfinished placeholder", null));
        if (IsPlaceholder(target)) done.Add(MoveToRecovered(target, "the placeholder", target));
        if (File.Exists(original))
        {
            if (File.Exists(target))
                done.Add($"left {Path.GetFileName(original)} alone: a file is at {Path.GetFileName(target)} too, so keep or delete the previous version yourself");
            else
            {
                using var h = NativeFile.OpenExclusive(original, out int error);
                int moved = h.IsInvalid ? error : NativeFile.Rename(h, target); // never over a file
                done.Add(moved == 0 ? $"put your original back at {Path.GetFileName(target)}" : $"couldn't put your original back (Windows error {moved}); it is at {original}");
            }
        }
        return done.Count == 0 ? "Nothing to clean up." : "Clean up: " + string.Join("; ", done) + ".";
    }

    // ---- The auto-write lock: on disk, beside the target (round 10) ----

    /// <summary>
    /// Where the marker that stops automatic writes to <paramref name="target"/> lives: in <see cref="RecoveredFolder"/>
    /// beside it, named after it. While it is there, Write on every change never writes the target, whatever the
    /// definition says (undone, unsaved, older, pasted); presses of Write and Run still do.
    /// </summary>
    public static string AutoLockPath(string target)
    {
        string full = Path.GetFullPath(target);
        return Path.Combine(Path.GetDirectoryName(full)!, RecoveredFolder, Path.GetFileName(full) + ".dittohopper-autowrite-off");
    }

    /// <summary>The marker's exact content: a fixed line, then one line saying what it is, for whoever finds it.</summary>
    public static byte[] AutoLockMarker(string target) => System.Text.Encoding.UTF8.GetBytes(
        $"DITTOHOPPER-AUTOWRITE-OFF v1\nA write to {Path.GetFileName(target)} was interrupted, so DittoHopper's Write Model won't write it automatically until Write on every change is switched back on (which removes this file).\n");

    /// <summary>Whether a marker stops automatic writes to <paramref name="target"/>: any file with its name does (fail safe). Its path, or null.</summary>
    public static string? AutoWriteLocked(string target)
    {
        string marker = AutoLockPath(target);
        return File.Exists(marker) || Directory.Exists(marker) ? marker : null;
    }

    /// <summary>
    /// Stops automatic writes to <paramref name="target"/>: its marker created (never over a file; one already there is left
    /// as it is), written and flushed. Null when the marker is there; otherwise why it couldn't be made.
    /// </summary>
    public static string? LockAutoWrite(string target)
    {
        string marker = AutoLockPath(target);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return $"the auto-write lock couldn't be made in {RecoveredFolder} ({ex.Message.TrimEnd('.')})";
        }
        using var h = NativeFile.CreateExclusive(marker, out int error);
        if (h.IsInvalid) return error is NativeFile.FileExists or NativeFile.AlreadyExists ? null : $"the auto-write lock couldn't be made (Windows error {error})";
        try
        {
            RandomAccess.Write(h, AutoLockMarker(target), 0);
            NativeFile.Flush(h);
        }
        catch (IOException) { } // (a part-written marker still stops automatic writes: any file with its name does)
        return null;
    }

    /// <summary>
    /// Lets automatic writes to <paramref name="target"/> resume: its marker opened with no sharing, its content verified
    /// through that handle as DittoHopper's own, and deleted through the same handle (it is DittoHopper's marker, not
    /// user data: the one file it deletes). Null when no marker is left; otherwise why it stays.
    /// </summary>
    public static string? UnlockAutoWrite(string target)
    {
        string marker = AutoLockPath(target);
        if (!File.Exists(marker)) return Directory.Exists(marker) ? $"{RecoveredFolder}\\{Path.GetFileName(marker)} is a folder, so automatic writes stay off for {Path.GetFileName(target)}" : null;
        using var h = NativeFile.OpenExclusive(marker, out int error);
        if (h.IsInvalid) return error is 2 or 3 ? null : $"its auto-write lock {RecoveredFolder}\\{Path.GetFileName(marker)} can't be opened (Windows error {error}), so automatic writes stay off for {Path.GetFileName(target)}";
        if (!HoldsAutoLock(h, target))
            return $"{RecoveredFolder}\\{Path.GetFileName(marker)} isn't DittoHopper's marker, so it is left, and automatic writes stay off for {Path.GetFileName(target)}: remove it yourself if it is yours";
        int removed = NativeFile.DeleteNow(h);
        return removed == 0 ? null : $"its auto-write lock {RecoveredFolder}\\{Path.GetFileName(marker)} couldn't be removed (Windows error {removed}), so automatic writes stay off for {Path.GetFileName(target)}";
    }

    private static bool HoldsAutoLock(SafeFileHandle h, string target)
    {
        try
        {
            long length = RandomAccess.GetLength(h);
            if (length >= 4096) return false;
            var bytes = new byte[length];
            if (RandomAccess.Read(h, bytes, 0) != length) return false;
            return string.Equals(System.Text.Encoding.UTF8.GetString(bytes), System.Text.Encoding.UTF8.GetString(AutoLockMarker(target)), StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Test hook: just before Clean up opens a file it found by name to move it (with that file's path).</summary>
    internal static Action<string>? BeforeCleanUpMove;

    /// <summary>
    /// Moves one leftover into <see cref="RecoveredFolder"/> beside it: opened with no sharing (nobody else can change,
    /// replace or move it meanwhile), verified through that handle when it must be the placeholder of
    /// <paramref name="markerOf"/>, then renamed through the same handle to a free name in that folder (never over a file;
    /// the same volume, so a rename, never a copy). What happened, as a sentence.
    /// </summary>
    private static string MoveToRecovered(string path, string what, string? markerOf)
    {
        string leaf = Path.GetFileName(path);
        BeforeCleanUpMove?.Invoke(path);
        using var h = NativeFile.OpenExclusive(path, out int error);
        if (h.IsInvalid)
            return error is 2 or 3 ? $"{leaf} was already gone"
                : error is NativeFile.SharingViolation or NativeFile.LockViolation ? $"left {leaf} in place: another program has it open"
                : $"left {leaf} in place: it can't be opened (Windows error {error})";
        if (markerOf is not null && !HoldsMarker(h, markerOf))
            return $"left {leaf} alone: it is no longer a DittoHopper placeholder (another program saved there)";
        string folder = Path.Combine(Path.GetDirectoryName(path)!, RecoveredFolder);
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return $"left {leaf} in place: {RecoveredFolder} couldn't be made beside it ({ex.Message.TrimEnd('.')})";
        }
        for (int n = 1; n <= 1000; n++)
        {
            string name = n == 1 ? leaf : $"{leaf} ({n})";
            int moved = NativeFile.Rename(h, Path.Combine(folder, name));
            if (moved == 0) return $"moved {what} to {RecoveredFolder}\\{name}; delete it when you're sure";
            if (moved is not (NativeFile.AlreadyExists or NativeFile.FileExists))
                return $"left {leaf} in place: it couldn't be moved into {RecoveredFolder} (Windows error {moved})";
        }
        return $"left {leaf} in place: {RecoveredFolder} has no free name for it";
    }

    /// <summary>Whether the open file holds exactly the marker of <paramref name="target"/> (the leaf compared without case), read through its handle.</summary>
    private static bool HoldsMarker(SafeFileHandle h, string target)
    {
        try
        {
            long length = RandomAccess.GetLength(h);
            if (length >= 4096) return false;
            var bytes = new byte[length];
            return RandomAccess.Read(h, bytes, 0) == length && IsMarker(bytes, target);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Whether an open file holds exactly <paramref name="content"/>, read through its handle.</summary>
    private static bool Holds(SafeFileHandle h, byte[] content)
    {
        try
        {
            if (RandomAccess.GetLength(h) != content.Length) return false;
            var bytes = new byte[content.Length];
            return RandomAccess.Read(h, bytes, 0) == content.Length && bytes.AsSpan().SequenceEqual(content);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>A staging file, held by its handle from creation until the write ends: published or discarded through it.</summary>
    private sealed class Staged(string path, SafeFileHandle handle)
    {
        public string Path { get; } = path;
        public SafeFileHandle Handle { get; } = handle;
        public bool Published { get; set; }

        public FileVersion? Version => NativeFile.Query(Handle)?.Version;

        /// <summary>Marks it to be deleted when its handle closes (never by path). True when it will be gone.</summary>
        public bool Discard()
        {
            if (Published || Handle.IsClosed) return false;
            DiscardError = NativeFile.DeleteOnClose(Handle);
            return DiscardError == 0;
        }

        /// <summary>The Win32 error of the last <see cref="Discard"/> (0: none).</summary>
        public int DiscardError { get; private set; }
    }

    /// <summary>
    /// Every file and folder one write creates (staging files, placeholders, folders), so a failure before the first
    /// replacement removes them all, through their handles.
    /// </summary>
    private sealed class Attempt
    {
        private readonly List<Staged> files = [];
        private readonly List<(string Path, SafeFileHandle Handle)> folders = []; // shallowest first, each held from its creation
        private readonly Dictionary<string, SafeFileHandle> placeholders = new(PathIdentity.Comparer);

        /// <summary>Where each reservation is now, tracked across its rename into place (round 9): prepared beside the target, then at it.</summary>
        private readonly Dictionary<string, string> reservedAt = new(PathIdentity.Comparer);

        /// <summary>
        /// Creates each missing level of <paramref name="folder"/>, shallowest first, one at a time (never one that exists),
        /// each created and opened in one call and held without delete sharing until the write ends (round 9): the folder
        /// held is the one this write created, and nobody can replace it meanwhile. A level another program creates first
        /// isn't this write's and is never held. Throws IOException.
        /// </summary>
        public void CreateFolder(string folder)
        {
            var missing = new Stack<string>();
            for (string? f = folder; f is not null && !Directory.Exists(f); f = System.IO.Path.GetDirectoryName(f)) missing.Push(f);
            while (missing.Count > 0)
            {
                string level = missing.Pop();
                BeforeFolderCreate?.Invoke(level);
                var h = NativeFile.CreateDirectoryHeld(level, out int error);
                if (h.IsInvalid)
                {
                    h.Dispose();
                    if (error == NativeFile.AlreadyExists && Directory.Exists(level)) continue; // made by someone else meanwhile: not ours
                    throw new IOException($"the folder {level} couldn't be created (Windows error {error})");
                }
                folders.Add((level, h));
                AfterFolderCreate?.Invoke(level);
            }
        }

        /// <summary>The target's staging file, created exclusively and held by its handle; a failed write discards it through that handle.</summary>
        public Staged Stage(string target, byte[] bytes)
        {
            string path = StagingPath(target);
            var handle = NativeFile.CreateExclusive(path, out int error);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                throw new IOException(error is NativeFile.FileExists or NativeFile.AlreadyExists
                    ? $"{System.IO.Path.GetFileName(path)} is already there (an earlier write's)"
                    : $"{System.IO.Path.GetFileName(path)} couldn't be created (Windows error {error})");
            }
            var staged = new Staged(path, handle);
            files.Add(staged);
            StagingCreated?.Invoke(path);
            RandomAccess.Write(handle, bytes, 0);
            if (!NativeFile.Flush(handle)) throw new IOException($"{System.IO.Path.GetFileName(path)} couldn't be flushed to disk");
            return staged;
        }

        /// <summary>
        /// Reserves an absent target: a placeholder created there (never over a file), filled with the marker, flushed, and
        /// held with no sharing until its new file replaces it. Null when reserved; otherwise why not.
        /// </summary>
        public string? Reserve(string path)
        {
            // Atomic: the marker is written and flushed in a side file first, then renamed into place (never over a file),
            // through its handle, which is then held. A crash leaves either that side file or a complete marker.
            string prepared = PlaceholderPath(path);
            var h = NativeFile.CreateExclusive(prepared, out int error);
            if (h.IsInvalid)
            {
                h.Dispose();
                return $"its placeholder couldn't be prepared (Windows error {error})";
            }
            // Owned from the moment it exists, before any byte is written: every way out below, and Undo, removes it
            // through this handle; a crash closes it.
            placeholders[path] = h;
            reservedAt[path] = prepared;
            try
            {
                PlaceholderCreated?.Invoke(path);
                RandomAccess.Write(h, Marker(path), 0);
                if (!NativeFile.Flush(h)) throw new IOException("it couldn't be flushed to disk");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Release(path);
                return $"its placeholder couldn't be written ({ex.Message.TrimEnd('.')})";
            }
            BeforeReserve?.Invoke(path);
            int renamed = NativeFile.Rename(h, path);
            if (renamed == 0) reservedAt[path] = path;
            if (renamed != 0)
            {
                Release(path);
                return File.Exists(path) || Directory.Exists(path) ? "a file appeared there since this review; review again" : $"it couldn't be reserved (Windows error {renamed})";
            }
            return null;
        }

        public SafeFileHandle? Placeholder(string path) => placeholders.TryGetValue(path, out var h) && !h.IsClosed ? h : null;

        /// <summary>
        /// Removes a placeholder this write still holds, through its handle, and closes it. True when there was one. Where
        /// Windows refuses to delete it, it is closed all the same and named in <see cref="Left"/>.
        /// </summary>
        public bool Release(string path)
        {
            if (!placeholders.Remove(path, out var h)) return false;
            reservedAt.Remove(path, out string? at);
            bool held = !h.IsClosed;
            if (held && NativeFile.DeleteOnClose(h) is int error and not 0)
                Left.Add($"{at ?? NativeFile.FinalPath(h) ?? PlaceholderPath(path)} (Windows error {error})"); // where it is, in full, as tracked
            h.Dispose();
            return held;
        }

        /// <summary>Side files this write made and then couldn't remove: they stay, and the next review shows them.</summary>
        public List<string> Left { get; } = [];

        /// <summary>
        /// Gives up one target: its staging file discarded and its reservation released, through their handles. "", or
        /// "; " and what Windows refused to remove, by full path and error.
        /// </summary>
        public string Abandon(string target, Staged? staged)
        {
            int mark = Left.Count;
            if (staged is { Published: false } s && !s.Handle.IsClosed && !s.Discard()) Left.Add($"{s.Path} (Windows error {s.DiscardError})");
            Release(target);
            return LeftSince(mark);
        }

        /// <summary>"; " and what was left since <paramref name="mark"/> (a count of <see cref="Left"/>), or "".</summary>
        public string LeftSince(int mark)
        {
            var left = Left.Skip(mark).ToList();
            return left.Count == 0 ? ""
                : $"; {string.Join(", ", left)} couldn't be removed and {(left.Count == 1 ? "is" : "are")} left there: the next review shows {(left.Count == 1 ? "it" : "them")}";
        }

        /// <summary>A note for the outcomes when something was left, or "".</summary>
        public string LeftNote => Left.Count == 0 ? ""
            : $"; {string.Join(", ", Left)} couldn't be removed and {(Left.Count == 1 ? "is" : "are")} left beside {(Left.Count == 1 ? "its file" : "their files")}: the next review shows {(Left.Count == 1 ? "it" : "them")}";

        /// <summary>
        /// Removes each folder this write created that is still empty, deepest first: one nothing was written into goes
        /// again. A folder with anything in it, or one that was there before, is never touched.
        /// </summary>
        public void RemoveEmptyFolders()
        {
            foreach (var entry in Enumerable.Reverse(folders).ToList()) // deepest first
            {
                var (folder, h) = entry;
                BeforeFolderRemove?.Invoke(folder);
                if (h.IsClosed) continue;
                // Held since this write created it, so it is that folder; removed only if empty.
                try
                {
                    if (Directory.EnumerateFileSystemEntries(folder).Any()) continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                // Deleted through that handle as it closes (now, so its parent can go next); Windows refuses it for a
                // folder that isn't empty by then.
                if (NativeFile.DeleteOnClose(h) != 0) continue;
                h.Dispose();
                folders.Remove(entry);
            }
        }

        /// <summary>Lets go of the folders this write created (kept, holding what was written).</summary>
        public void CloseFolders()
        {
            foreach (var (_, h) in folders) h.Dispose();
            folders.Clear();
        }

        /// <summary>Closes what is still held (a crash leaves those files, which the next review reads).</summary>
        public void CloseAll()
        {
            foreach (var h in placeholders.Values) h.Dispose();
        }

        public void Undo()
        {
            foreach (var s in files)
            {
                if (!s.Published && !s.Handle.IsClosed && !s.Discard()) Left.Add($"{s.Path} (Windows error {s.DiscardError})");
                s.Handle.Dispose();
            }
            foreach (string path in placeholders.Keys.ToList()) Release(path);
            RemoveEmptyFolders();
        }
    }
}

/// <summary>
/// Test-only: stands for the process stopping (a crash, a power cut) at a hook. The write never catches it, so whatever it
/// had done stays on disk as it was: the side files the next review reads.
/// </summary>
internal sealed class Interruption(string message) : Exception(message);
