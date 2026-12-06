using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace MklinkGui;

public enum LinkType
{
    Junction,
    SymbolicLink
}

public enum OperationMode
{
    MoveAndLink,
    LinkOnly
}

public sealed record MoveProgress(
    string Stage,
    int FilesCopied,
    int TotalFiles,
    long BytesCopied,
    long TotalBytes)
{
    public double Percent =>
        TotalBytes > 0
            ? Math.Clamp((double)BytesCopied / TotalBytes * 100.0, 0, 100)
            : (TotalFiles > 0 ? Math.Clamp((double)FilesCopied / TotalFiles * 100.0, 0, 100) : 0);
}

public sealed record ValidationResult(
    bool IsValid,
    string? ErrorMessage,
    string? LinkPath,
    string? TargetPath);

public sealed record MklinkResult(
    bool Success,
    string Message,
    string Command,
    string? LinkPath = null,
    string? TargetPath = null,
    bool RequiresElevation = false);

public static class MklinkService
{
    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string GetFlag(LinkType linkType) =>
        linkType == LinkType.Junction ? "/J" : "/D";

    public static string NormalizeFolderPath(string path)
    {
        var trimmed = path.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
            return string.Empty;

        try
        {
            var full = Path.GetFullPath(trimmed);
            var root = Path.GetPathRoot(full);
            if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            return full;
        }
        catch
        {
            return trimmed;
        }
    }

    public static string SuggestFolderName(string sourceFolder)
    {
        var normalized = NormalizeFolderPath(sourceFolder);
        if (string.IsNullOrWhiteSpace(normalized))
            return string.Empty;

        var name = Path.GetFileName(normalized);
        return string.IsNullOrWhiteSpace(name) ? string.Empty : name;
    }

    public static bool IsRootPath(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath))
            return false;
        try
        {
            var root = Path.GetPathRoot(normalizedPath);
            return string.Equals(normalizedPath, root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSubPathOf(string candidateChild, string parent)
    {
        var childWithSep = candidateChild.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var parentWithSep = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return childWithSep.StartsWith(parentWithSep, StringComparison.OrdinalIgnoreCase);
    }

    public static ValidationResult Validate(
        string sourceFolder,
        string destinationParent,
        string folderName,
        LinkType linkType,
        OperationMode mode)
    {
        var source = NormalizeFolderPath(sourceFolder);
        var destParent = NormalizeFolderPath(destinationParent);
        var cleanName = folderName.Trim();

        if (string.IsNullOrWhiteSpace(source))
            return new ValidationResult(false, "Choose the existing source folder.", null, null);

        if (!Directory.Exists(source))
            return new ValidationResult(false, "The source folder does not exist.", null, null);

        if (mode == OperationMode.MoveAndLink)
        {
            if (IsRootPath(source))
                return new ValidationResult(false, "Cannot move a drive root folder.", null, null);

            try
            {
                var attrs = File.GetAttributes(source);
                if (attrs.HasFlag(FileAttributes.ReparsePoint))
                    return new ValidationResult(false, "The source folder is already a symbolic link or junction.", null, null);
            }
            catch (Exception ex)
            {
                return new ValidationResult(false, $"Cannot inspect source folder: {ex.Message}", null, null);
            }
        }

        if (string.IsNullOrWhiteSpace(destParent))
            return new ValidationResult(false, "Choose the destination folder.", null, null);

        if (!Directory.Exists(destParent))
            return new ValidationResult(false, "The destination folder does not exist.", null, null);

        if (string.IsNullOrWhiteSpace(cleanName))
            return new ValidationResult(false, "Enter a folder name for the destination.", null, null);

        var invalidChars = Path.GetInvalidFileNameChars();
        if (cleanName.IndexOfAny(invalidChars) >= 0 || cleanName is "." or "..")
            return new ValidationResult(false, "The folder name contains invalid characters.", null, null);

        string combinedDestPath;
        try
        {
            combinedDestPath = Path.Combine(destParent, cleanName);
        }
        catch (Exception ex)
        {
            return new ValidationResult(false, $"Invalid destination path: {ex.Message}", null, null);
        }

        // In MoveAndLink mode:
        //   New home (Target) = combinedDestPath (e.g. D:\Games\BigGame)
        //   Link created at   = source (e.g. C:\Games\BigGame)
        // In LinkOnly mode:
        //   Target            = source (e.g. C:\Games\BigGame)
        //   Link created at   = combinedDestPath (e.g. D:\Links\BigGame)
        var linkPath = mode == OperationMode.MoveAndLink ? source : combinedDestPath;
        var targetPath = mode == OperationMode.MoveAndLink ? combinedDestPath : source;

        if (linkType == LinkType.Junction && targetPath.StartsWith(@"\\", StringComparison.Ordinal))
            return new ValidationResult(false, "Directory Junctions (/J) only support local paths. Switch to Symbolic Link (/D) for network paths.", linkPath, targetPath);

        if (string.Equals(combinedDestPath, source, StringComparison.OrdinalIgnoreCase))
            return new ValidationResult(false, "The destination path cannot be the same as the source folder.", linkPath, targetPath);

        if (mode == OperationMode.MoveAndLink && IsSubPathOf(combinedDestPath, source))
            return new ValidationResult(false, "Cannot move a folder into itself.", linkPath, targetPath);

        if (Directory.Exists(combinedDestPath) || File.Exists(combinedDestPath))
            return new ValidationResult(false, $"A folder or file already exists at:\n{combinedDestPath}", linkPath, targetPath);

        return new ValidationResult(true, null, linkPath, targetPath);
    }

    public static string BuildCommandDisplay(string linkPath, string targetPath, LinkType linkType)
    {
        var flag = GetFlag(linkType);
        var linkText = string.IsNullOrWhiteSpace(linkPath) ? "<LinkPath>" : linkPath;
        var targetText = string.IsNullOrWhiteSpace(targetPath) ? "<TargetPath>" : targetPath;
        return $"mklink {flag} \"{linkText}\" \"{targetText}\"";
    }

    public static async Task<MklinkResult> ExecuteAsync(
        string sourceFolder,
        string destinationParent,
        string folderName,
        LinkType linkType,
        OperationMode mode,
        bool runAsAdministrator = false,
        IProgress<MoveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var validation = Validate(sourceFolder, destinationParent, folderName, linkType, mode);
        if (!validation.IsValid || string.IsNullOrWhiteSpace(validation.LinkPath) || string.IsNullOrWhiteSpace(validation.TargetPath))
        {
            var preview = BuildCommandDisplay(validation.LinkPath ?? string.Empty, validation.TargetPath ?? string.Empty, linkType);
            return new MklinkResult(false, validation.ErrorMessage ?? "Invalid inputs.", preview, validation.LinkPath, validation.TargetPath);
        }

        var linkPath = validation.LinkPath;
        var targetPath = validation.TargetPath;
        var displayCommand = BuildCommandDisplay(linkPath, targetPath, linkType);

        if (mode == OperationMode.MoveAndLink)
        {
            // Step 1: Move source folder -> targetPath
            var moveResult = await MoveDirectorySafeAsync(sourceFolder: linkPath, destinationFolder: targetPath, progress, cancellationToken);
            if (!moveResult.Success)
            {
                return new MklinkResult(false, moveResult.Message, displayCommand, linkPath, targetPath);
            }
        }

        // Step 2: Create mklink at linkPath -> targetPath
        progress?.Report(new MoveProgress("Creating link with mklink...", 1, 1, 1, 1));
        var flag = GetFlag(linkType);
        var cmdArgs = $"/c \"mklink {flag} \"{linkPath}\" \"{targetPath}\"\"";

        var linkResult = runAsAdministrator
            ? await RunElevatedAsync(cmdArgs, displayCommand, linkPath, targetPath)
            : await RunStandardAsync(cmdArgs, displayCommand, linkPath, targetPath, linkType);

        if (!linkResult.Success && mode == OperationMode.MoveAndLink)
        {
            var note = $"{linkResult.Message}\n\nNote: Your files were safely moved to:\n{targetPath}\nYou can create the link at the original path once permissions are granted.";
            return linkResult with { Message = note };
        }

        if (linkResult.Success && mode == OperationMode.MoveAndLink)
        {
            return linkResult with
            {
                Message = $"Moved folder contents to:\n{targetPath}\n\nAnd created {flag} link at:\n{linkPath}"
            };
        }

        return linkResult;
    }

    private static async Task<(bool Success, string Message)> MoveDirectorySafeAsync(
        string sourceFolder,
        string destinationFolder,
        IProgress<MoveProgress>? progress,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            try
            {
                var sourceRoot = Path.GetPathRoot(sourceFolder);
                var destRoot = Path.GetPathRoot(destinationFolder);
                var sameVolume = string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase);

                if (sameVolume)
                {
                    progress?.Report(new MoveProgress("Moving folder on same drive...", 0, 1, 0, 1));
                    Directory.Move(sourceFolder, destinationFolder);
                    progress?.Report(new MoveProgress("Move complete.", 1, 1, 1, 1));
                    return (true, "Moved folder on same drive.");
                }

                // Cross-drive move: scan, check free space, copy all files/folders, then remove source.
                progress?.Report(new MoveProgress("Scanning source folder...", 0, 0, 0, 0));

                var allDirs = Directory.GetDirectories(sourceFolder, "*", SearchOption.AllDirectories);
                var allFiles = Directory.GetFiles(sourceFolder, "*", SearchOption.AllDirectories);

                long totalBytes = 0;
                foreach (var file in allFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalBytes += new FileInfo(file).Length;
                }

                // Check destination drive free space
                if (!string.IsNullOrWhiteSpace(destRoot) && !destRoot.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    var drive = new DriveInfo(destRoot);
                    if (drive.IsReady && drive.AvailableFreeSpace < totalBytes)
                    {
                        return (false,
                            $"Not enough free space on {drive.Name}. Need {FormatBytes(totalBytes)}, available {FormatBytes(drive.AvailableFreeSpace)}.");
                    }
                }

                Directory.CreateDirectory(destinationFolder);
                foreach (var dir in allDirs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(sourceFolder, dir);
                    Directory.CreateDirectory(Path.Combine(destinationFolder, rel));
                }

                int filesCopied = 0;
                long bytesCopied = 0;
                const int bufferSize = 1024 * 1024; // 1 MB buffer
                var buffer = new byte[bufferSize];

                foreach (var srcFile in allFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(sourceFolder, srcFile);
                    var dstFile = Path.Combine(destinationFolder, rel);

                    using (var input = new FileStream(srcFile, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize))
                    using (var output = new FileStream(dstFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize))
                    {
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            output.Write(buffer, 0, read);
                            bytesCopied += read;
                            progress?.Report(new MoveProgress(
                                $"Copying files ({filesCopied}/{allFiles.Length}) — {FormatBytes(bytesCopied)} / {FormatBytes(totalBytes)}",
                                filesCopied,
                                allFiles.Length,
                                bytesCopied,
                                totalBytes));
                        }
                    }

                    // Preserve timestamps and attributes
                    var srcInfo = new FileInfo(srcFile);
                    File.SetCreationTimeUtc(dstFile, srcInfo.CreationTimeUtc);
                    File.SetLastWriteTimeUtc(dstFile, srcInfo.LastWriteTimeUtc);
                    File.SetAttributes(dstFile, srcInfo.Attributes);

                    filesCopied++;
                    progress?.Report(new MoveProgress(
                        $"Copying files ({filesCopied}/{allFiles.Length}) — {FormatBytes(bytesCopied)} / {FormatBytes(totalBytes)}",
                        filesCopied,
                        allFiles.Length,
                        bytesCopied,
                        totalBytes));
                }

                progress?.Report(new MoveProgress("Removing original source folder...", allFiles.Length, allFiles.Length, totalBytes, totalBytes));

                // Clear read-only attributes inside source before deleting so deletion succeeds cleanly
                ClearReadOnlyAttributes(sourceFolder);
                Directory.Delete(sourceFolder, recursive: true);

                return (true, "Moved folder across drives.");
            }
            catch (OperationCanceledException)
            {
                return (false, "Operation was canceled. Your original source folder was not deleted.");
            }
            catch (Exception ex)
            {
                return (false, $"Failed to move folder: {ex.Message}\nMake sure no apps are currently using files inside the source folder.");
            }
        }, cancellationToken);
    }

    private static void ClearReadOnlyAttributes(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var attrs = File.GetAttributes(file);
            if (attrs.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }
        }
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }

    private static async Task<MklinkResult> RunStandardAsync(
        string cmdArgs,
        string displayCommand,
        string linkPath,
        string targetPath,
        LinkType linkType)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = cmdArgs,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                return new MklinkResult(false, "Failed to start cmd.exe.", displayCommand, linkPath, targetPath);

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();

            if (process.ExitCode == 0)
            {
                var msg = string.IsNullOrWhiteSpace(stdout)
                    ? $"Link created at {linkPath}"
                    : stdout;
                return new MklinkResult(true, msg, displayCommand, linkPath, targetPath);
            }

            var combinedError = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            if (string.IsNullOrWhiteSpace(combinedError))
                combinedError = $"mklink exited with code {process.ExitCode}.";

            var needsElevation =
                linkType == LinkType.SymbolicLink ||
                combinedError.Contains("sufficient privilege", StringComparison.OrdinalIgnoreCase) ||
                combinedError.Contains("Access is denied", StringComparison.OrdinalIgnoreCase);

            return new MklinkResult(false, combinedError, displayCommand, linkPath, targetPath, needsElevation);
        }
        catch (Exception ex)
        {
            return new MklinkResult(false, $"Error running mklink: {ex.Message}", displayCommand, linkPath, targetPath);
        }
    }

    private static async Task<MklinkResult> RunElevatedAsync(
        string cmdArgs,
        string displayCommand,
        string linkPath,
        string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = cmdArgs,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                return new MklinkResult(false, "Failed to start elevated cmd.exe.", displayCommand, linkPath, targetPath);

            await process.WaitForExitAsync();

            if (process.ExitCode == 0 && Directory.Exists(linkPath))
            {
                return new MklinkResult(
                    true,
                    $"Link created (as Administrator) at:\n{linkPath}",
                    displayCommand,
                    linkPath,
                    targetPath);
            }

            return new MklinkResult(
                false,
                $"Elevated mklink failed (exit code {process.ExitCode}). Check that both paths are accessible.",
                displayCommand,
                linkPath,
                targetPath);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new MklinkResult(false, "Administrator prompt was canceled.", displayCommand, linkPath, targetPath, RequiresElevation: true);
        }
        catch (Exception ex)
        {
            return new MklinkResult(false, $"Failed to run as Administrator: {ex.Message}", displayCommand, linkPath, targetPath);
        }
    }

    public static (bool Success, string Message) RemoveLinkSafely(string linkPath)
    {
        try
        {
            if (!Directory.Exists(linkPath))
                return (false, "That link no longer exists.");

            var attrs = File.GetAttributes(linkPath);
            if (!attrs.HasFlag(FileAttributes.ReparsePoint))
                return (false, "Refused to remove: this folder is not a symbolic link or junction.");

            Directory.Delete(linkPath, recursive: false);
            return (true, $"Removed link: {linkPath}");
        }
        catch (Exception ex)
        {
            return (false, $"Could not remove link: {ex.Message}");
        }
    }
}
