using System.IO.Compression;

namespace AlbionProfit.App.Services;

/// <summary>
/// Full, local backup and restore of every durable store. The app keeps all user
/// data - account/character settings, tax rate, server, premium, specs and filters,
/// watchlist and rules, optimizer weights and presets, actual trades, journal
/// sessions and entries, trade/loot/storage/gathering history, alerts, lifecycle,
/// capture and retention settings - in SQLite files under the store directory.
/// Copying those files therefore captures everything a per-module CSV could not.
/// </summary>
/// <remarks>
/// A backup is a single zip of consistent, self-contained database snapshots. Live
/// stores are copied with SQLite <c>VACUUM INTO</c> under their own gate, so the zip
/// never holds a torn database or a <c>-wal</c>/<c>-shm</c> sidecar. Restore stages
/// into a sibling temp directory, validates the archive and atomically swaps it into
/// place, rolling back on any failure. It refuses the live store directory itself.
/// </remarks>
public static class BackupService
{
    public const string BackupExtension = ".zip";

    public const string BackupFilter = "AlbionProfit backup (*.zip)|*.zip|All files (*.*)|*.*";

    /// <summary>
    /// Upper bound on the total uncompressed bytes a restore will extract; guards
    /// against zip bombs. A real store is far below this, and tests may lower it.
    /// </summary>
    internal static long MaxTotalUncompressedBytes = 1L << 30; // 1 GiB

    /// <summary>Headless seam for the live store directory used by the restore guard.</summary>
    internal static Func<string> LiveStoreDirectoryProvider = static () => AppServices.StoreDirectory;

    /// <summary>Test seam invoked after staging/validation but before the swap.</summary>
    internal static Action? BeforeSwapHook;

    /// <summary>True when <paramref name="path"/> is the live store directory or an ancestor of it.</summary>
    public static bool IsLiveStoreTarget(string path)
    {
        var live = LiveStoreDirectoryProvider();
        if (string.IsNullOrWhiteSpace(live)) return false;
        var root = Path.GetFullPath(path);
        var liveFull = Path.GetFullPath(live);
        return IsSameOrAncestor(root, liveFull) || IsSameOrAncestor(liveFull, root);
    }

    private static bool IsSameOrAncestor(string candidate, string path)
    {
        var prefix = candidate.EndsWith(Path.DirectorySeparatorChar)
            ? candidate
            : candidate + Path.DirectorySeparatorChar;
        return string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSidecar(string relativeName)
    {
        var name = Path.GetFileName(relativeName);
        return name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checkpoints every open store, snapshots every live store under
    /// <paramref name="sourceDirectory"/> into a temp directory, stages the remaining
    /// files, and archives only the consistent snapshots. Returns the archived count.
    /// </summary>
    public static int Backup(string destinationZipPath, string sourceDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationZipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException($"Store directory not found: {sourceDirectory}");

        // Flush committed WAL frames into the main DB files before reading them. Registry
        // entries are process-wide, so this covers every store the app opened, not a
        // hard-coded filename list. Live stores are then snapshotted with VACUUM INTO.
        SqliteDatabase.CheckpointAll();

        var destination = Path.GetFullPath(destinationZipPath);
        var source = Path.GetFullPath(sourceDirectory);
        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        var snapshotRoot = Path.Combine(Path.GetTempPath(),
            "albionprofit-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(snapshotRoot);

        // Write to a sibling temp file and move it into place so an interrupted backup
        // never leaves a half-written zip that looks complete.
        var temporary = destination + ".tmp";
        var archived = 0;
        try
        {
            // Consistent snapshots of every live store, taken under each store's gate.
            SqliteDatabase.SnapshotAll(snapshotRoot, source);

            // Stage non-database files and any closed (unregistered) databases. A live
            // store already has a snapshot staged at the same relative path, so its raw
            // file (and any -wal/-shm sidecars) is never copied.
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(file);
                // A backup written into the store directory must never include itself,
                // and staging never lives inside the source tree.
                if (string.Equals(full, destination, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(full, temporary, StringComparison.OrdinalIgnoreCase)
                    || IsSameOrAncestor(snapshotRoot, full))
                    continue;

                var relative = Path.GetRelativePath(source, full);
                if (IsSidecar(relative)) continue; // -wal/-shm are never restored

                var staged = Path.Combine(snapshotRoot, relative);
                if (File.Exists(staged)) continue; // already captured as a snapshot

                var stagedParent = Path.GetDirectoryName(staged);
                if (!string.IsNullOrEmpty(stagedParent)) Directory.CreateDirectory(stagedParent);
                File.Copy(full, staged, overwrite: true);
            }

            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(snapshotRoot, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var full = Path.GetFullPath(file);
                    var relative = Path.GetRelativePath(snapshotRoot, full);
                    if (IsSidecar(relative)) continue; // defensive: no sidecars in a backup
                    archive.CreateEntryFromFile(full, relative, CompressionLevel.Optimal);
                    archived++;
                }
            }

            File.Move(temporary, destination, overwrite: true);
            return archived;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            try { Directory.Delete(snapshotRoot, recursive: true); }
            catch (IOException) { /* temp cleanup is best effort */ }
        }
    }

    /// <summary>
    /// Validates a backup, extracts it into a temp directory and atomically swaps it
    /// into <paramref name="targetDirectory"/>. The live store directory (or a parent
    /// of it) is refused. On any failure the original target is left intact. Returns
    /// the number of restored files.
    /// </summary>
    public static int Restore(string backupZipPath, string targetDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupZipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);
        if (!File.Exists(backupZipPath))
            throw new FileNotFoundException("Backup file not found.", backupZipPath);

        var root = Path.GetFullPath(targetDirectory);
        if (IsLiveStoreTarget(root))
            throw new InvalidOperationException(
                "Refusing to restore into the live store directory (or a parent of it). Choose a different folder.");

        using var archive = ZipFile.OpenRead(backupZipPath);

        // Validate every entry before writing anything: reject alternate data streams,
        // zip-slip paths and archives whose declared uncompressed size is a zip bomb.
        long totalUncompressed = 0;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (name.Contains(':', StringComparison.Ordinal))
                throw new InvalidDataException($"Backup contains an unsafe path (alternate data stream): '{name}'.");

            var full = Path.GetFullPath(Path.Combine(root, name));
            // Reject zip-slip entries (../ or absolute paths) before writing anything.
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Backup contains an unsafe path: '{name}'.");

            if (IsSidecar(name) || string.IsNullOrEmpty(Path.GetFileName(name)))
                continue; // -wal/-shm sidecars and directory entries are ignored

            totalUncompressed += entry.Length;
            if (totalUncompressed > MaxTotalUncompressedBytes)
                throw new InvalidDataException(
                    $"Backup exceeds the maximum allowed uncompressed size of {MaxTotalUncompressedBytes} bytes.");
        }

        // Stage into a sibling of the target so the swap is same-volume and atomic.
        var staging = root + ".albion-restore-" + Guid.NewGuid().ToString("N");
        var previous = root + ".albion-restore-old-" + Guid.NewGuid().ToString("N");
        var movedPrevious = false;
        var swapped = false;
        try
        {
            Directory.CreateDirectory(staging);
            var stagingPrefix = staging.EndsWith(Path.DirectorySeparatorChar)
                ? staging
                : staging + Path.DirectorySeparatorChar;
            var restored = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = entry.FullName;
                if (IsSidecar(name)) continue; // restore ignores sidecar entries

                var full = Path.GetFullPath(Path.Combine(staging, name));
                if (!full.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Backup contains an unsafe path: '{name}'.");

                if (string.IsNullOrEmpty(Path.GetFileName(name)))
                {
                    Directory.CreateDirectory(full);
                    continue;
                }

                var entryParent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(entryParent)) Directory.CreateDirectory(entryParent);
                entry.ExtractToFile(full, overwrite: true);
                restored++;
            }

            // Validate the staged data before touching the live target.
            if (!Directory.EnumerateFiles(staging, "*.db", SearchOption.AllDirectories).Any())
                throw new InvalidDataException("Backup does not contain any database files.");

            BeforeSwapHook?.Invoke();

            if (Directory.Exists(root))
            {
                Directory.Move(root, previous);
                movedPrevious = true;
            }
            try
            {
                Directory.Move(staging, root);
                swapped = true;
            }
            catch
            {
                if (movedPrevious && !Directory.Exists(root))
                {
                    Directory.Move(previous, root);
                    movedPrevious = false;
                }
                throw;
            }

            if (movedPrevious)
            {
                try { Directory.Delete(previous, recursive: true); }
                catch (IOException) { /* the original is already restored at root */ }
            }
            return restored;
        }
        finally
        {
            if (!swapped && Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (IOException) { /* best effort */ }
            }
            if (movedPrevious && !swapped && !Directory.Exists(root) && Directory.Exists(previous))
            {
                // A failure before the swap must leave the original exactly where it was.
                try { Directory.Move(previous, root); }
                catch (IOException) { /* best effort */ }
            }
        }
    }
}
