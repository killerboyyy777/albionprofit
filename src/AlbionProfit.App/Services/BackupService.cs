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
/// A backup is a single zip so the DB files and their WAL sidecars stay together and
/// the user gets one portable file. Every registered store is checkpointed before
/// the copy so committed WAL frames are in the main .db files. Restore always writes
/// into a caller-chosen fresh directory; it never touches the live store directory
/// while the app holds open connections to it.
/// </remarks>
public static class BackupService
{
    public const string BackupExtension = ".zip";

    public const string BackupFilter = "AlbionProfit backup (*.zip)|*.zip|All files (*.*)|*.*";

    /// <summary>
    /// Checkpoints every open store, then archives every file in <paramref name="sourceDirectory"/>
    /// into <paramref name="destinationZipPath"/>. Returns the number of archived files.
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
        // hard-coded filename list.
        SqliteDatabase.CheckpointAll();

        var destination = Path.GetFullPath(destinationZipPath);
        var source = Path.GetFullPath(sourceDirectory);
        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        // Write to a sibling temp file and move it into place so an interrupted backup
        // never leaves a half-written zip that looks complete.
        var temporary = destination + ".tmp";
        var archived = 0;
        try
        {
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var full = Path.GetFullPath(file);
                    // A backup written into the store directory must never include itself.
                    if (string.Equals(full, destination, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(full, temporary, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var relative = Path.GetRelativePath(source, full);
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
        }
    }

    /// <summary>
    /// Extracts a backup into <paramref name="targetDirectory"/>, which should be a
    /// fresh directory (a new install or a side-by-side data folder). Existing files
    /// with the same name are overwritten so a restore is repeatable. Returns the
    /// number of restored files.
    /// </summary>
    public static int Restore(string backupZipPath, string targetDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupZipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);
        if (!File.Exists(backupZipPath))
            throw new FileNotFoundException("Backup file not found.", backupZipPath);

        var root = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(root);
        var restored = 0;
        using var archive = ZipFile.OpenRead(backupZipPath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = Path.GetFullPath(Path.Combine(root, entry.FullName));
            // Reject zip-slip entries (../ or absolute paths) before writing anything.
            var prefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Backup contains an unsafe path: '{entry.FullName}'.");

            if (string.IsNullOrEmpty(Path.GetFileName(entry.FullName)))
            {
                Directory.CreateDirectory(full);
                continue;
            }

            var parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            entry.ExtractToFile(full, overwrite: true);
            restored++;
        }
        return restored;
    }
}
