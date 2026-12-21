using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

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

    /// <summary>
    /// Test seam invoked immediately after the initial <c>SnapshotAll</c>, before the
    /// raw-file staging loop. Lets a test open/register a store "late" (while a backup
    /// is already running) to prove it is snapshotted rather than raw-copied.
    /// </summary>
    internal static Action? AfterInitialSnapshotHook;

    /// <summary>
    /// Test seam invoked after the second <c>SnapshotAll</c> and immediately before the
    /// FINAL snapshot pass (which runs just before the archive is opened). Lets a test
    /// register a store at the point that used to be the last chance to enter the zip.
    /// </summary>
    internal static Action? BeforeFinalSnapshotHook;

    /// <summary>
    /// Test seam invoked inside the archive phase, after the final <c>SnapshotAll</c> but
    /// before the zip is sealed, while <see cref="SqliteDatabase.RegistrationGate"/> is
    /// held by the backup. Lets a test attempt to register a store from another thread and
    /// prove that registration waits until the archive completes instead of being missed or
    /// captured as a torn raw copy. Must not block on a store that is waiting for the gate.
    /// </summary>
    internal static Action? InsideArchiveHook;

    /// <summary>
    /// Test seam invoked on the validation command just before <c>PRAGMA quick_check</c>
    /// runs. Lets a test inject a transient (busy/locked) failure into restore validation.
    /// </summary>
    internal static Action<SqliteCommand>? BeforeValidationCheckHook;

    /// <summary>
    /// Test seam invoked after the first directory rename (root -&gt; previous) and
    /// before the second (staging -&gt; root). A failure here deliberately leaves the
    /// recovery marker and both directories in place for <see cref="RecoverPendingSwap"/>.
    /// </summary>
    internal static Action? BetweenRenamesHook;

    /// <summary>
    /// Directory holding one JSON marker per swap that was started but may not have
    /// completed. Exposed internally so tests can assert a marker was left behind.
    /// </summary>
    internal static string PendingSwapDirectory =>
        Path.Combine(Path.GetTempPath(), "albionprofit-restore-pending");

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

    // ---- Swap crash-recovery -------------------------------------------------------------

    private sealed class PendingSwap
    {
        public string Root { get; set; } = "";
        public string Staging { get; set; } = "";
        public string Previous { get; set; } = "";
    }

    private static string MarkerPathFor(string root)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(root));
        return Path.Combine(PendingSwapDirectory,
            Convert.ToHexString(digest.AsSpan(0, 8)) + ".json");
    }

    /// <summary>Writes the marker durably before the first rename so a crash on either
    /// side of the two <see cref="Directory.Move"/> calls is always recoverable.</summary>
    private static void WriteRecoveryMarker(string root, string staging, string previous)
    {
        Directory.CreateDirectory(PendingSwapDirectory);
        var marker = MarkerPathFor(root);
        var scratch = marker + ".tmp";
        var payload = JsonSerializer.Serialize(new PendingSwap
        {
            Root = root, Staging = staging, Previous = previous
        });
        using (var stream = new FileStream(scratch, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
                writer.Write(payload);
            stream.Flush(flushToDisk: true);
        }
        File.Move(scratch, marker, overwrite: true);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private static void TryMoveDirectory(string from, string to)
    {
        try
        {
            if (Directory.Exists(from) && !Directory.Exists(to))
                Directory.Move(from, to);
        }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    /// <summary>
    /// Completes or undoes any swap interrupted by a crash. Call this on application
    /// startup (from AppServices, before any store opens) - AppServices is owned by a
    /// different scope, so this method is public rather than wired in here. It is also
    /// invoked defensively at the start of every <see cref="Backup"/> and
    /// <see cref="Restore"/>. Returns the number of pending swaps resolved.
    /// </summary>
    public static int RecoverPendingSwap()
    {
        if (!Directory.Exists(PendingSwapDirectory)) return 0;

        var recovered = 0;
        foreach (var marker in Directory.EnumerateFiles(PendingSwapDirectory, "*.json"))
        {
            PendingSwap? pending;
            try { pending = JsonSerializer.Deserialize<PendingSwap>(File.ReadAllText(marker)); }
            catch { TryDeleteFile(marker); continue; }

            if (pending is null || string.IsNullOrWhiteSpace(pending.Root)
                || string.IsNullOrWhiteSpace(pending.Staging)
                || string.IsNullOrWhiteSpace(pending.Previous))
            {
                TryDeleteFile(marker);
                continue;
            }

            try
            {
                FinishOrUndo(pending);
                recovered++;
            }
            catch (IOException) { /* leave the marker for a later attempt */ }
            catch (UnauthorizedAccessException) { /* leave the marker for a later attempt */ }
        }
        return recovered;
    }

    private static void FinishOrUndo(PendingSwap pending)
    {
        var root = Path.GetFullPath(pending.Root);
        var staging = Path.GetFullPath(pending.Staging);
        var previous = Path.GetFullPath(pending.Previous);

        if (Directory.Exists(root))
        {
            // The second rename already succeeded (or the first never ran): the target
            // is present, so discard any stranded staging/original directories.
            TryDeleteDirectory(staging);
            TryDeleteDirectory(previous);
        }
        else if (Directory.Exists(staging))
        {
            // Validated staging is ready but the target is missing: finish the swap.
            Directory.Move(staging, root);
            TryDeleteDirectory(previous);
        }
        else if (Directory.Exists(previous))
        {
            // Only the original remains: undo the interrupted swap.
            Directory.Move(previous, root);
        }
        TryDeleteFile(MarkerPathFor(root));
    }

    // ---- Staged database validation ------------------------------------------------------

    private const long TenMiB = 10L * 1024 * 1024;
    private const int MinValidationTimeoutSeconds = 30;
    private const int MaxValidationTimeoutSeconds = 300;
    private const int ValidationMaxAttempts = 3;
    private const int ValidationRetryDelayMs = 25;

    /// <summary>
    /// Bounded, size-scaled timeout for staged validation: at least 30 s, plus 5 s for
    /// every 10 MiB of database, capped at 300 s. A hard-coded 5 s limit aborted
    /// <c>quick_check</c> on a large-but-valid DB (1 GiB is allowed) on a slow disk.
    /// </summary>
    internal static int ValidationTimeoutSeconds(long byteCount)
    {
        var scaled = Math.Max(MinValidationTimeoutSeconds, (byteCount / TenMiB) * 5);
        return (int)Math.Min(scaled, MaxValidationTimeoutSeconds);
    }

    /// <summary>
    /// Only a genuinely corrupt (11) or non-database (26) file is a format rejection.
    /// BUSY/LOCKED/timeouts and other operational failures are transient: treating them
    /// as corruption rejected a good backup. Mirrors AppServices.IsCorruption.
    /// </summary>
    internal static bool IsValidationCorruption(Exception ex) =>
        ex is SqliteException sqlite && sqlite.SqliteErrorCode is 11 or 26;

    /// <summary>True for a transient validation failure (not cancellation, not corruption).</summary>
    internal static bool IsTransientValidationFailure(Exception ex) =>
        ex is not OperationCanceledException && !IsValidationCorruption(ex);

    /// <summary>
    /// Opens a staged database read-only and runs <c>PRAGMA quick_check</c> under a
    /// bounded, size-scaled command timeout. A CRC-valid zip can still carry a corrupt
    /// database, so checking that some *.db exists is not enough. Transient read failures
    /// (busy/locked/timeout) are retried then reported as transient, never as corruption.
    /// </summary>
    private static void ValidateStagedDatabase(string path)
    {
        long bytes;
        try { bytes = new FileInfo(path).Length; }
        catch (Exception) { bytes = 0; }

        var timeout = ValidationTimeoutSeconds(bytes);
        var name = Path.GetFileName(path);

        for (var attempt = 1; attempt <= ValidationMaxAttempts; attempt++)
        {
            string? result;
            try
            {
                var builder = new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = timeout
                };
                using var connection = new SqliteConnection(builder.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA quick_check;";
                command.CommandTimeout = timeout;
                BeforeValidationCheckHook?.Invoke(command);
                result = Convert.ToString(command.ExecuteScalar());
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsTransientValidationFailure(ex))
            {
                if (attempt == ValidationMaxAttempts)
                    // A transient busy/locked/timeout is NOT a format rejection. Use IOException
                    // so the UI can distinguish "temporarily unavailable" (retryable) from the
                    // InvalidDataException raised below for genuine corruption/bad format.
                    throw new IOException(
                        $"Backup database '{name}' could not be validated because it was temporarily " +
                        "unavailable (busy, locked or the check timed out) after " +
                        $"{ValidationMaxAttempts} attempts. This is a transient failure, " +
                        "not a database-format rejection.", ex);
                Thread.Sleep(ValidationRetryDelayMs * attempt);
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidDataException(
                    $"Backup database '{name}' is not a valid SQLite database.", ex);
            }

            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Backup database '{name}' failed quick_check: {result ?? "(no result)"}");
            return;
        }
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

        // Finish any swap a previous run crashed halfway through before doing new work.
        RecoverPendingSwap();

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
            AfterInitialSnapshotHook?.Invoke();

            // Stage non-database files and any closed (unregistered) databases. A live
            // store already has a snapshot staged at the same relative path, so its raw
            // file (and any -wal/-shm sidecars) is never copied. A store registered only
            // after the snapshot above is skipped here too and picked up by the second
            // SnapshotAll below, so newly opened stores are never raw-copied with their
            // WAL left behind.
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
                if (SqliteDatabase.IsRegisteredFile(full))
                    continue; // live store: captured by SnapshotAll, never raw-copied

                var staged = Path.Combine(snapshotRoot, relative);
                if (File.Exists(staged)) continue; // already captured as a snapshot

                var stagedParent = Path.GetDirectoryName(staged);
                if (!string.IsNullOrEmpty(stagedParent)) Directory.CreateDirectory(stagedParent);
                File.Copy(full, staged, overwrite: true);
            }

            // Re-enumerate the registry: a store opened while staging ran is now snapshotted
            // under its own gate. VacuumInto overwrites any raw copy that raced the check.
            cancellationToken.ThrowIfCancellationRequested();
            SqliteDatabase.SnapshotAll(snapshotRoot, source);

            // LAST CHANCE: a store registered after the pass above (Backup runs under
            // Task.Run while the UI can open stores) would otherwise be missing from the
            // zip: its file was either raw-copied during staging with its WAL skipped, or
            // did not exist yet. Take one final snapshot immediately before opening the
            // archive to close that window; VacuumInto replaces any earlier raw copy with
            // a consistent snapshot that includes the committed WAL rows.
            BeforeFinalSnapshotHook?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();

            // Close the registry race: hold the SAME gate that store registration and
            // disposal take across BOTH the final SnapshotAll and the whole archive phase.
            // Without this, a store could register after SnapshotAll enumerated the
            // moment-in-time Registry.Keys but before the zip was sealed, leaving it
            // missing from the archive or present only as a torn raw copy. Now a store
            // opening during this window waits until the archive is complete. The gate is
            // a plain monitor held only across synchronous work - no await, and Backup is
            // never invoked from within it - so the UI cannot be blocked on it and there
            // is no lock-order inversion with a store's own Gate.
            lock (SqliteDatabase.RegistrationGate)
            {
                SqliteDatabase.SnapshotAll(snapshotRoot, source);

                using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
                {
                    InsideArchiveHook?.Invoke();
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

        // Finish any swap a previous run crashed halfway through before doing new work.
        RecoverPendingSwap();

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
        var interrupted = false; // a hook failed between the renames: leave recovery state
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

            // Validate the staged data before touching the live target. A CRC-valid zip
            // can still hold a corrupt database, so run quick_check on every staged db.
            var databases = Directory.EnumerateFiles(staging, "*.db", SearchOption.AllDirectories).ToArray();
            if (databases.Length == 0)
                throw new InvalidDataException("Backup does not contain any database files.");
            foreach (var database in databases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateStagedDatabase(database);
            }
            // A snapshot inherits WAL journal mode from its source; read-only validation
            // can materialize -wal/-shm sidecars. They must never be swapped into the live
            // store: every restored DB starts clean in its own journal mode.
            foreach (var sidecar in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                         .Where(file => IsSidecar(Path.GetRelativePath(staging, file))).ToArray())
                TryDeleteFile(sidecar);

            BeforeSwapHook?.Invoke();

            // Record the swap intent before the first rename. A crash between the two
            // moves is then recovered by RecoverPendingSwap on the next entry.
            WriteRecoveryMarker(root, staging, previous);

            if (Directory.Exists(root))
            {
                Directory.Move(root, previous);
                movedPrevious = true;
            }

            try
            {
                BetweenRenamesHook?.Invoke();
            }
            catch
            {
                // Leave the marker plus both directories in place: the next startup or
                // Backup/Restore entry will finish or undo the swap.
                interrupted = true;
                throw;
            }

            Directory.Move(staging, root);
            swapped = true;

            if (movedPrevious)
            {
                try { Directory.Delete(previous, recursive: true); }
                catch (IOException) { /* the original is already restored at root */ }
            }
            return restored;
        }
        finally
        {
            if (!interrupted)
            {
                if (!swapped && Directory.Exists(staging))
                    TryDeleteDirectory(staging);
                if (movedPrevious && !swapped && !Directory.Exists(root) && Directory.Exists(previous))
                    TryMoveDirectory(previous, root); // failure before the swap restores the original
            }
            // A successful swap (or a failure that was rolled back) must not leave a marker.
            // An interrupted swap keeps it so recovery can finish or undo the move.
            if (!interrupted) TryDeleteFile(MarkerPathFor(root));
        }
    }
}
