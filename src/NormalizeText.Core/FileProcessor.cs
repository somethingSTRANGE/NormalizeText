// -------------------------------------------------------------------------------------
// <copyright file="FileProcessor.cs">
//   Copyright (c) 2026 Michael Ryan
//   Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>
// -------------------------------------------------------------------------------------

namespace NormalizeText.Core;

public sealed class FileProcessor(
    NormalizationOptions options,
    string? backupRoot = null,
    Func<DateTime>? clockOverride = null)
{
    private static readonly string[] vcsDirectoryNames = [".git", ".svn"];

    private readonly string backupRootDirectory = backupRoot ?? DefaultBackupRootDirectory();

    private readonly Func<DateTime> clock = clockOverride ?? (() => DateTime.Now);

    /// <summary>Resolves <paramref name="targets"/> to files and normalizes each one.</summary>
    /// <param name="targets">File and/or folder paths; folders are walked recursively.</param>
    /// <param name="outputPath">Where to write output, or <see langword="null"/> to normalize in
    ///     place.</param>
    /// <param name="disableBackups">Skip the automatic backup of in-place modified files.</param>
    /// <param name="preserveTimestamps">Give every written file the source file's original
    ///     creation and last-write times, instead of the time of this run. Backups always keep
    ///     the original timestamps, regardless of this flag.</param>
    /// <returns>The run's outcome and statistics.</returns>
    public FileRunOutcome Run(
        IReadOnlyList<string> targets,
        string? outputPath,
        bool disableBackups = false,
        bool preserveTimestamps = false)
    {
        var resolveResult = ResolveFiles(targets);
        if (resolveResult.Error is not null)
        {
            return FileRunOutcome.Fail(resolveResult.Error);
        }

        var files = resolveResult.Files;
        var destinationError = ValidateOutputPath(outputPath, files.Count);
        if (destinationError is not null)
        {
            return FileRunOutcome.Fail(destinationError);
        }

        EnsureOutputDirectoryExists(outputPath, files.Count);

        var settings = new RunSettings(
            files.Count,
            outputPath,
            NeedsBackup: !disableBackups && outputPath is null,
            preserveTimestamps);
        var state = new RunState
            {
                Stats =
                    {
                        DirectoriesSkipped = resolveResult.SkippedDirectories.Count,
                    },
            };

        foreach (var file in files)
        {
            this.ProcessFile(file, settings, state);
        }

        return FileRunOutcome.Ok(
            state.Stats,
            state.SkippedFiles,
            state.FailedFiles,
            resolveResult.SkippedDirectories,
            state.BackupDirectory);
    }

    /// <summary>Writes <paramref name="originalContent"/> to the backup session directory and
    ///     stamps it with the original file's timestamps.</summary>
    /// <remarks>A backup should be a faithful copy of the original, timestamps included - not a
    ///     file that looks like it was created at the moment of the run. Applied
    ///     unconditionally, independent of <c>--preserve-timestamps</c>, which only governs the
    ///     normalized output.</remarks>
    private static void BackUpOriginalFile(
        ResolvedFile file,
        string backupDirectory,
        byte[] originalContent,
        FileTimestamps originalTimestamps)
    {
        var relative = Path.GetRelativePath(file.Root, file.Path);
        var backupPath = Path.Combine(backupDirectory, relative);
        var backupDir = Path.GetDirectoryName(backupPath);
        if (!string.IsNullOrEmpty(backupDir) && !Directory.Exists(backupDir))
        {
            Directory.CreateDirectory(backupDir);
        }

        File.WriteAllBytes(backupPath, originalContent);
        originalTimestamps.ApplyTo(backupPath);
    }

    private static string DefaultBackupRootDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Strange",
            "NormalizeText",
            "Backup");
    }

    /// <summary>Determines whether <paramref name="path"/> ends with a directory separator.</summary>
    /// <remarks>A trailing separator ("out\" or "out/") is treated as an unambiguous "this is a
    ///     directory" signal even when it doesn't exist yet. This is the same convention tools
    ///     like robocopy/rsync use to tell "copy into this folder" apart from "copy to this
    ///     exact file path" for a not-yet-existing destination.</remarks>
    private static bool EndsInDirectorySeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar);
    }

    private static void EnsureOutputDirectoryExists(string? outputPath, int fileCount)
    {
        if (outputPath is not null
            && ((fileCount > 1) || EndsInDirectorySeparator(outputPath))
            && !Directory.Exists(outputPath))
        {
            Directory.CreateDirectory(outputPath);
        }
    }

    private static IEnumerable<string> EnumerateFilesExcludingVcsDirectories(
        string root,
        string directory,
        List<string> skippedDirectories)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            yield return file;
        }

        foreach (var subDirectory in Directory.EnumerateDirectories(directory))
        {
            if (IsVcsDirectory(subDirectory))
            {
                skippedDirectories.Add(Path.GetRelativePath(root, subDirectory));
                continue;
            }

            foreach (var file in EnumerateFilesExcludingVcsDirectories(root, subDirectory, skippedDirectories))
            {
                yield return file;
            }
        }
    }

    private static bool IsVcsDirectory(string directory)
    {
        var name = Path.GetFileName(directory);
        return vcsDirectoryNames.Any(vcsName => string.Equals(name, vcsName, StringComparison.OrdinalIgnoreCase));
    }

    private static void RecordFailure(ResolvedFile file, Exception ex, RunState state)
    {
        state.Stats.FilesFailed++;
        state.FailedFiles.Add(new FailedFileInfo(RelativeToRoot(file), ex.Message));
    }

    private static void RecordModified(NormalizationResult result, RunState state)
    {
        state.Stats.FilesModified++;
        if (result.BomChanged)
        {
            state.Stats.BomsChanged++;
        }

        if (result.EolChanged)
        {
            state.Stats.EolsChanged++;
        }
    }

    /// <summary>Computes <paramref name="file"/>'s path relative to whichever target produced
    ///     it, for display in warning/error messages.</summary>
    /// <remarks>Reusing the same "root" already used for backup/output placement means a message
    ///     reads e.g. "Editor\Foo.cs" instead of repeating the full dropped-folder path on every
    ///     single line.</remarks>
    private static string RelativeToRoot(ResolvedFile file)
    {
        return Path.GetRelativePath(file.Root, file.Path);
    }

    private static string ResolveDestination(ResolvedFile file, string? outputPath, int fileCount)
    {
        if (outputPath is null)
        {
            return file.Path;
        }

        if (fileCount > 1)
        {
            var relative = Path.GetRelativePath(file.Root, file.Path);
            return Path.Combine(outputPath, relative);
        }

        return Directory.Exists(outputPath) || EndsInDirectorySeparator(outputPath)
            ? Path.Combine(outputPath, Path.GetFileName(file.Path))
            : outputPath;
    }

    private static (IReadOnlyList<ResolvedFile> Files, IReadOnlyList<string> SkippedDirectories, string? Error)
        ResolveFiles(IReadOnlyList<string> targets)
    {
        var files = new List<ResolvedFile>();
        var skippedDirectories = new List<string>();

        foreach (var target in targets)
        {
            if (File.Exists(target))
            {
                var root = Path.GetDirectoryName(Path.GetFullPath(target)) ?? target;
                files.Add(new ResolvedFile(target, root));
            }
            else if (Directory.Exists(target))
            {
                foreach (var file in EnumerateFilesExcludingVcsDirectories(target, target, skippedDirectories))
                {
                    files.Add(new ResolvedFile(file, target));
                }
            }
            else
            {
                return (files, skippedDirectories, $"Target not found: '{target}'.");
            }
        }

        return (files, skippedDirectories, null);
    }

    private static string? ValidateOutputPath(string? outputPath, int fileCount)
    {
        if (outputPath is null || (fileCount <= 1))
        {
            return null;
        }

        if (File.Exists(outputPath))
        {
            return $"--output '{outputPath}' is a single file, but {fileCount} input files were resolved. "
                + "--output must be a directory when normalizing multiple files.";
        }

        return null;
    }

    private string CreateBackupSessionDirectory()
    {
        var sessionDirectoryName = BackupPaths.BuildSessionDirectoryName(this.clock());
        var sessionDirectory = Path.Combine(this.backupRootDirectory, sessionDirectoryName);
        Directory.CreateDirectory(sessionDirectory);
        return sessionDirectory;
    }

    private void ProcessFile(ResolvedFile file, RunSettings settings, RunState state)
    {
        state.Stats.FilesProcessed++;

        byte[] content;
        try
        {
            content = File.ReadAllBytes(file.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecordFailure(file, ex, state);
            return;
        }

        var result = TextNormalizer.Normalize(content, options);

        if (result.Skipped)
        {
            state.Stats.FilesSkipped++;
            state.SkippedFiles.Add(new SkippedFileInfo(RelativeToRoot(file), result.DetectedEncoding));
            return;
        }

        var changed = result.BomChanged || result.EolChanged;

        // Only write when something actually changed, or when --output sends the file to a
        // different location entirely (a copy is expected there even if the content needed no
        // fixing). When processing in place, a file that's already conformant is left completely
        // untouched - no rewrite, no backup, no mtime change.
        if (!changed && settings.OutputPath is null)
        {
            return;
        }

        var written = this.TryWriteNormalizedFile(file, settings, changed, content, result, state);
        if (!written || !changed)
        {
            return;
        }

        RecordModified(result, state);
    }

    private bool TryWriteNormalizedFile(
        ResolvedFile file,
        RunSettings settings,
        bool changed,
        byte[] content,
        NormalizationResult result,
        RunState state)
    {
        try
        {
            // Captured before anything is written: once an in-place overwrite happens, the
            // original last-write time is gone.
            var originalTimestamps = FileTimestamps.Read(file.Path);

            if (settings.NeedsBackup && changed)
            {
                state.BackupDirectory ??= this.CreateBackupSessionDirectory();
                BackUpOriginalFile(file, state.BackupDirectory, content, originalTimestamps);
                state.Stats.FilesBackedUp++;
            }

            var destination = ResolveDestination(file, settings.OutputPath, settings.FileCount);
            var destinationDir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(destinationDir) && !Directory.Exists(destinationDir))
            {
                Directory.CreateDirectory(destinationDir);
            }

            File.WriteAllBytes(destination, result.OutputBytes!);

            if (settings.PreserveTimestamps)
            {
                originalTimestamps.ApplyTo(destination);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecordFailure(file, ex, state);
            return false;
        }
    }

    private sealed class RunState
    {
        public string? BackupDirectory { get; set; }

        public List<FailedFileInfo> FailedFiles { get; } = [];

        public List<SkippedFileInfo> SkippedFiles { get; } = [];

        public RunStats Stats { get; } = new();
    }

    /// <summary>A file's creation and last-write times, in UTC.</summary>
    /// <remarks>Last-access time is deliberately not included: it mostly tracks reads, Windows
    ///     often doesn't maintain it at all, and it says nothing about a file's age.</remarks>
    private readonly record struct FileTimestamps(DateTime CreationTimeUtc, DateTime LastWriteTimeUtc)
    {
        public static FileTimestamps Read(string path)
        {
            return new FileTimestamps(File.GetCreationTimeUtc(path), File.GetLastWriteTimeUtc(path));
        }

        public void ApplyTo(string path)
        {
            File.SetCreationTimeUtc(path, this.CreationTimeUtc);
            File.SetLastWriteTimeUtc(path, this.LastWriteTimeUtc);
        }
    }

    /// <summary>Per-run settings that stay fixed across every file in the batch.</summary>
    private sealed record RunSettings(int FileCount, string? OutputPath, bool NeedsBackup, bool PreserveTimestamps);

    private sealed record ResolvedFile(string Path, string Root);
}
