using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Xunit;

namespace Filer.Host.Tests;

public sealed class LocalFileOperationsTests : IDisposable
{
    private readonly string _tempRoot;

    public LocalFileOperationsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filer-fileops-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors on locked temp files.
        }
    }

    private LocalStorageProvider CreateProvider(
        string volumeId = "vol-local-test",
        bool isReadOnly = false,
        ILocalShellFileOperations? shellOperations = null)
    {
        var snapshot = new LocalDriveSnapshot
        {
            VolumeId = volumeId,
            RootNativePath = _tempRoot,
            VolumeLabel = "TestDisk",
            FileSystem = "NTFS",
            DriveType = LocalDriveType.Fixed,
            TotalBytes = 100L * 1024 * 1024 * 1024,
            FreeBytes = 50L * 1024 * 1024 * 1024,
            IsReady = true,
            IsReadOnly = isReadOnly,
        };

        return new LocalStorageProvider(snapshot, shellOperations: shellOperations);
    }

    // ---- WindowsLongPath tests ----

    [Fact]
    public void WindowsLongPath_AddsExtendedPrefix_ForLongWindowsDriveAndUncPaths()
    {
        var longDrivePath = @"C:\" + new string('a', 260) + @"\file.txt";
        var extendedDrive = WindowsLongPath.ToExtendedPath(longDrivePath, isWindows: true);
        Assert.Equal(@"\\?\" + longDrivePath, extendedDrive);
        Assert.Equal(longDrivePath, WindowsLongPath.StripExtendedPrefix(extendedDrive));

        var longUncPath = @"\\fileserver\share\" + new string('b', 250) + @"\doc.md";
        var extendedUnc = WindowsLongPath.ToExtendedPath(longUncPath, isWindows: true);
        Assert.Equal(@"\\?\UNC\fileserver\share\" + new string('b', 250) + @"\doc.md", extendedUnc);
        Assert.Equal(longUncPath, WindowsLongPath.StripExtendedPrefix(extendedUnc));

        // Short paths and non-Windows hosts stay untouched.
        var shortPath = @"C:\Users\Demo\file.txt";
        Assert.Equal(shortPath, WindowsLongPath.ToExtendedPath(shortPath, isWindows: true));
        Assert.Equal(longDrivePath, WindowsLongPath.ToExtendedPath(longDrivePath, isWindows: false));

        // Already-prefixed paths are not double-prefixed.
        Assert.Equal(extendedDrive, WindowsLongPath.ToExtendedPath(extendedDrive, isWindows: true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("bad:name")]
    [InlineData("bad*name")]
    [InlineData("bad?name")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("COM1")]
    public void WindowsLongPath_ValidateEntryName_RejectsInvalidWindowsNames(string invalidName)
    {
        var ex = Assert.Throws<StorageException>(() =>
            WindowsLongPath.ValidateEntryName(invalidName, isWindows: true, "vol-local-c", "/" + invalidName));
        Assert.Equal(StorageErrorCode.InvalidPath, ex.ErrorCode);
    }

    // ---- CreateDirectory & CreateFile tests ----

    [Fact]
    public async Task CreateDirectoryAsync_CreatesFolderAndEnforcesParentAndConflictRules()
    {
        var provider = CreateProvider();

        var created = await provider.CreateDirectoryAsync("/Projects");
        Assert.Equal("Projects", created.Name);
        Assert.Equal(FileKind.Folder, created.Kind);
        Assert.Equal("/Projects", created.Path);
        Assert.True(Directory.Exists(Path.Combine(_tempRoot, "Projects")));

        // Duplicate throws AlreadyExists
        var dupEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CreateDirectoryAsync("/Projects"));
        Assert.Equal(StorageErrorCode.AlreadyExists, dupEx.ErrorCode);

        // Missing parent with CreateParents = false throws PathNotFound
        var missingParentEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CreateDirectoryAsync("/Missing/Child", new CreateDirectoryOptions { CreateParents = false }));
        Assert.Equal(StorageErrorCode.PathNotFound, missingParentEx.ErrorCode);

        // Missing parent with CreateParents = true succeeds
        var nested = await provider.CreateDirectoryAsync(
            "/Nested/A/B",
            new CreateDirectoryOptions { CreateParents = true });
        Assert.Equal("/Nested/A/B", nested.Path);
        Assert.True(Directory.Exists(Path.Combine(_tempRoot, "Nested", "A", "B")));
    }

    [Fact]
    public async Task CreateFileAsync_CreatesFileAndHandlesOverwriteAndDirectoryConflict()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/Docs");

        var file = await provider.CreateFileAsync("/Docs/notes.txt");
        Assert.Equal("notes.txt", file.Name);
        Assert.Equal(FileKind.Document, file.Kind);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "Docs", "notes.txt")));

        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Docs", "notes.txt"), "hello world");

        var existsEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CreateFileAsync("/Docs/notes.txt", new CreateFileOptions { Overwrite = false }));
        Assert.Equal(StorageErrorCode.AlreadyExists, existsEx.ErrorCode);

        var overwritten = await provider.CreateFileAsync(
            "/Docs/notes.txt",
            new CreateFileOptions { Overwrite = true });
        Assert.Equal(0, overwritten.SizeBytes);

        var dirEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CreateFileAsync("/Docs"));
        Assert.Equal(StorageErrorCode.IsADirectory, dirEx.ErrorCode);
    }

    // ---- MoveAsync (Rename & Same-volume Move) tests ----

    [Fact]
    public async Task MoveAsync_RenamesAndMovesFilesAndDirectoriesWithConflictStrategies()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/Src");
        await provider.CreateDirectoryAsync("/Dst");

        var srcFile = Path.Combine(_tempRoot, "Src", "report.txt");
        await File.WriteAllTextAsync(srcFile, "v1");

        // Rename in place
        var renamed = await provider.MoveAsync("/Src/report.txt", "/Src/report-final.txt");
        Assert.Equal("/Src/report-final.txt", renamed.Path);
        Assert.False(File.Exists(srcFile));
        Assert.True(File.Exists(Path.Combine(_tempRoot, "Src", "report-final.txt")));

        // Conflict: Fail
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Dst", "report-final.txt"), "existing");
        var failEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/Src/report-final.txt", "/Dst/report-final.txt", ConflictResolution.Fail));
        Assert.Equal(StorageErrorCode.AlreadyExists, failEx.ErrorCode);

        // Conflict: Skip keeps both untouched
        var skipped = await provider.MoveAsync("/Src/report-final.txt", "/Dst/report-final.txt", ConflictResolution.Skip);
        Assert.Equal("/Dst/report-final.txt", skipped.Path);
        Assert.Equal("existing", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "Dst", "report-final.txt")));
        Assert.True(File.Exists(Path.Combine(_tempRoot, "Src", "report-final.txt")));

        // Conflict: KeepBoth creates "report-final (2).txt"
        var kept = await provider.MoveAsync("/Src/report-final.txt", "/Dst/report-final.txt", ConflictResolution.KeepBoth);
        Assert.Equal("/Dst/report-final (2).txt", kept.Path);
        Assert.Equal("report-final (2).txt", kept.Name);
        Assert.Equal("v1", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "Dst", "report-final (2).txt")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "Src", "report-final.txt")));

        // Conflict: Overwrite replaces destination file
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Src", "overwrite.txt"), "new-content");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Dst", "overwrite.txt"), "old-content");
        var overwritten = await provider.MoveAsync("/Src/overwrite.txt", "/Dst/overwrite.txt", ConflictResolution.Overwrite);
        Assert.Equal("/Dst/overwrite.txt", overwritten.Path);
        Assert.Equal("new-content", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "Dst", "overwrite.txt")));
    }

    [Fact]
    public async Task MoveAsync_RejectsMovingDirectoryIntoOwnDescendant()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/Parent/Child", new CreateDirectoryOptions { CreateParents = true });

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/Parent", "/Parent/Child/MovedParent"));
        Assert.Equal(StorageErrorCode.InvalidOperation, ex.ErrorCode);
    }

    // ---- CopyAsync (Same-volume Copy) tests ----

    [Fact]
    public async Task CopyAsync_CopiesFilesAndDirectoriesRecursivelyAndSupportsKeepBothDuplicate()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/Folder/Sub", new CreateDirectoryOptions { CreateParents = true });
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Folder", "a.txt"), "alpha");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Folder", "Sub", "b.txt"), "beta");

        // Same-folder duplicate with KeepBoth
        var dupFile = await provider.CopyAsync("/Folder/a.txt", "/Folder/a.txt", ConflictResolution.KeepBoth);
        Assert.Equal("/Folder/a (2).txt", dupFile.Path);
        Assert.Equal("alpha", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "Folder", "a (2).txt")));

        // Recursive directory copy
        var copiedDir = await provider.CopyAsync("/Folder", "/FolderCopy", ConflictResolution.Fail);
        Assert.Equal("/FolderCopy", copiedDir.Path);
        Assert.Equal("alpha", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "FolderCopy", "a.txt")));
        Assert.Equal("beta", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "FolderCopy", "Sub", "b.txt")));

        // Directory copy with KeepBoth
        var dupDir = await provider.CopyAsync("/Folder", "/Folder", ConflictResolution.KeepBoth);
        Assert.Equal("/Folder (2)", dupDir.Path);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "Folder (2)", "Sub", "b.txt")));

        // Reject copying directory into its own subdirectory
        var invalidEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CopyAsync("/Folder", "/Folder/Sub/Loop"));
        Assert.Equal(StorageErrorCode.InvalidOperation, invalidEx.ErrorCode);
    }

    [Fact]
    public async Task CopyAsync_OverwriteReplacesDestinationSymlinksWithoutModifyingLinkTargets()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/SrcDir");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "SrcDir", "payload.txt"), "new-payload");

        await provider.CreateDirectoryAsync("/ExternalTarget");
        var externalFile = Path.Combine(_tempRoot, "ExternalTarget", "payload.txt");
        await File.WriteAllTextAsync(externalFile, "untouched-original");

        var destDirLink = Path.Combine(_tempRoot, "DestLink");
        if (TryCreateDirectoryLink(destDirLink, Path.Combine(_tempRoot, "ExternalTarget")))
        {
            var copiedDir = await provider.CopyAsync("/SrcDir", "/DestLink", ConflictResolution.Overwrite);
            Assert.Equal("/DestLink", copiedDir.Path);
            Assert.Null(new DirectoryInfo(destDirLink).LinkTarget);
            Assert.Equal(0, (int)(new DirectoryInfo(destDirLink).Attributes & FileAttributes.ReparsePoint));
            Assert.Equal("new-payload", await File.ReadAllTextAsync(Path.Combine(destDirLink, "payload.txt")));
            Assert.Equal("untouched-original", await File.ReadAllTextAsync(externalFile));
        }

        // File symlink overwrite should also replace the link itself without modifying its target.
        var srcFile = Path.Combine(_tempRoot, "fresh.txt");
        await File.WriteAllTextAsync(srcFile, "fresh-content");
        var externalTargetFile = Path.Combine(_tempRoot, "external-file.txt");
        await File.WriteAllTextAsync(externalTargetFile, "original-file");
        var destFileLink = Path.Combine(_tempRoot, "dest-file-link.txt");
        if (!TryCreateFileSymbolicLink(destFileLink, externalTargetFile))
        {
            return;
        }

        var copiedFile = await provider.CopyAsync("/fresh.txt", "/dest-file-link.txt", ConflictResolution.Overwrite);
        Assert.Equal("/dest-file-link.txt", copiedFile.Path);
        Assert.Null(new FileInfo(destFileLink).LinkTarget);
        Assert.Equal("fresh-content", await File.ReadAllTextAsync(destFileLink));
        Assert.Equal("original-file", await File.ReadAllTextAsync(externalTargetFile));
    }

    [Fact]
    public async Task CopyAndMoveAsync_RejectDestinationInsideSymlinkedAncestorOfSource()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/Source/Child", new CreateDirectoryOptions { CreateParents = true });
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Source", "Child", "data.txt"), "hello");

        var aliasPath = Path.Combine(_tempRoot, "Alias");
        if (!TryCreateDirectoryLink(aliasPath, Path.Combine(_tempRoot, "Source")))
        {
            return;
        }

        var copyEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CopyAsync("/Source", "/Alias/Source", ConflictResolution.Fail));
        Assert.Equal(StorageErrorCode.InvalidOperation, copyEx.ErrorCode);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "Source", "Source")));

        var nestedCopyEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CopyAsync("/Source", "/Alias/Child/Loop", ConflictResolution.Fail));
        Assert.Equal(StorageErrorCode.InvalidOperation, nestedCopyEx.ErrorCode);

        var moveEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/Source", "/Alias/Source", ConflictResolution.Fail));
        Assert.Equal(StorageErrorCode.InvalidOperation, moveEx.ErrorCode);
    }

    [Fact]
    public async Task CopyAndMoveAsync_RejectOverwritingDirectoryWithSymlinkToTargetOrAncestor()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/Reports/Q4", new CreateDirectoryOptions { CreateParents = true });
        var reportFile = Path.Combine(_tempRoot, "Reports", "Q4", "summary.txt");
        await File.WriteAllTextAsync(reportFile, "important-data");

        await provider.CreateDirectoryAsync("/Shortcuts");
        if (!TryCreateDirectorySymbolicLink(
                Path.Combine(_tempRoot, "Shortcuts", "Reports"),
                Path.Combine(_tempRoot, "Reports")) ||
            !TryCreateDirectorySymbolicLink(
                Path.Combine(_tempRoot, "Shortcuts", "ReportsAncestor"),
                Path.Combine(_tempRoot, "Reports", "Q4")))
        {
            return;
        }

        // Copying a symlink over its own target directory must fail without deleting /Reports
        var copyTargetEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CopyAsync("/Shortcuts/Reports", "/Reports", ConflictResolution.Overwrite));
        Assert.Equal(StorageErrorCode.InvalidOperation, copyTargetEx.ErrorCode);
        Assert.Null(new DirectoryInfo(Path.Combine(_tempRoot, "Reports")).LinkTarget);
        Assert.Equal("important-data", await File.ReadAllTextAsync(reportFile));

        // Copying a symlink over an ancestor of its target directory must also fail
        var copyAncestorEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CopyAsync("/Shortcuts/ReportsAncestor", "/Reports", ConflictResolution.Overwrite));
        Assert.Equal(StorageErrorCode.InvalidOperation, copyAncestorEx.ErrorCode);
        Assert.Equal("important-data", await File.ReadAllTextAsync(reportFile));

        // Moving a symlink over its own target directory with Overwrite must also fail
        var moveTargetEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/Shortcuts/Reports", "/Reports", ConflictResolution.Overwrite));
        Assert.Equal(StorageErrorCode.InvalidOperation, moveTargetEx.ErrorCode);
        Assert.Equal("important-data", await File.ReadAllTextAsync(reportFile));
    }

    [Fact]
    public async Task CopyAndMoveAsync_HandlePhysicallyEquivalentEntriesThroughDirectoryLink()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/Real/Sub", new CreateDirectoryOptions { CreateParents = true });
        var docPath = Path.Combine(_tempRoot, "Real", "doc.txt");
        await File.WriteAllTextAsync(docPath, "do-not-truncate");
        var subFilePath = Path.Combine(_tempRoot, "Real", "Sub", "item.txt");
        await File.WriteAllTextAsync(subFilePath, "keep-me");

        var aliasPath = Path.Combine(_tempRoot, "Alias");
        if (!TryCreateDirectoryLink(aliasPath, Path.Combine(_tempRoot, "Real")))
        {
            return;
        }

        // Overwrite-copying a file onto itself via an alias must fail with InvalidOperation and preserve content.
        var copyFileEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CopyAsync("/Alias/doc.txt", "/Real/doc.txt", ConflictResolution.Overwrite));
        Assert.Equal(StorageErrorCode.InvalidOperation, copyFileEx.ErrorCode);
        Assert.Equal("do-not-truncate", await File.ReadAllTextAsync(docPath));

        // Overwrite-copying a directory onto itself via an alias must fail with InvalidOperation.
        var copyDirEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CopyAsync("/Alias/Sub", "/Real/Sub", ConflictResolution.Overwrite));
        Assert.Equal(StorageErrorCode.InvalidOperation, copyDirEx.ErrorCode);

        // Moving a directory onto the same physical directory via an alias should be a safe no-op.
        var movedDir = await provider.MoveAsync("/Alias/Sub", "/Real/Sub", ConflictResolution.Overwrite);
        Assert.Equal("/Real/Sub", movedDir.Path);
        Assert.Equal("keep-me", await File.ReadAllTextAsync(subFilePath));
    }

    [Fact]
    public async Task CopyAndMoveAsync_RejectOverwritingAncestorOfSource()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/Tree/Tree/Tree", new CreateDirectoryOptions { CreateParents = true });
        var sourceFile = Path.Combine(_tempRoot, "Tree", "Tree", "report.txt");
        var nestedFile = Path.Combine(_tempRoot, "Tree", "Tree", "Tree", "report.txt");
        await File.WriteAllTextAsync(sourceFile, "original-source");
        await File.WriteAllTextAsync(nestedFile, "nested-other");

        // Copying /Tree/Tree over its ancestor /Tree with Overwrite must be rejected without modifying source files.
        var copyEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CopyAsync("/Tree/Tree", "/Tree", ConflictResolution.Overwrite));
        Assert.Equal(StorageErrorCode.InvalidOperation, copyEx.ErrorCode);
        Assert.Equal("original-source", await File.ReadAllTextAsync(sourceFile));
        Assert.Equal("nested-other", await File.ReadAllTextAsync(nestedFile));

        // Moving /Tree/Tree over its ancestor /Tree with Overwrite must also be rejected.
        var moveEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/Tree/Tree", "/Tree", ConflictResolution.Overwrite));
        Assert.Equal(StorageErrorCode.InvalidOperation, moveEx.ErrorCode);
        Assert.Equal("original-source", await File.ReadAllTextAsync(sourceFile));

        // Physical ancestor overlap through a directory link must also be rejected.
        var aliasPath = Path.Combine(_tempRoot, "TreeAlias");
        if (TryCreateDirectoryLink(aliasPath, Path.Combine(_tempRoot, "Tree")))
        {
            var aliasCopyEx = await Assert.ThrowsAsync<StorageException>(() =>
                provider.CopyAsync("/TreeAlias/Tree", "/Tree", ConflictResolution.Overwrite));
            Assert.Equal(StorageErrorCode.InvalidOperation, aliasCopyEx.ErrorCode);
            Assert.Equal("original-source", await File.ReadAllTextAsync(sourceFile));
        }
    }

    [Fact]
    public async Task OverwriteMoveAndCopy_SucceedsWithReadOnlyTargetsAndLeavesNoBackupDirs()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/NewDir");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "NewDir", "fresh.txt"), "new");

        await provider.CreateDirectoryAsync("/OldDir/Inner", new CreateDirectoryOptions { CreateParents = true });
        var roNestedFile = Path.Combine(_tempRoot, "OldDir", "Inner", "locked.txt");
        await File.WriteAllTextAsync(roNestedFile, "old");
        File.SetAttributes(roNestedFile, File.GetAttributes(roNestedFile) | FileAttributes.ReadOnly);

        try
        {
            var moved = await provider.MoveAsync("/NewDir", "/OldDir", ConflictResolution.Overwrite);
            Assert.Equal("/OldDir", moved.Path);
            Assert.True(File.Exists(Path.Combine(_tempRoot, "OldDir", "fresh.txt")));

            // Verify no leftover .filer-overwrite-* backup directories remain.
            var leftovers = Directory.GetDirectories(_tempRoot, ".filer-overwrite-*");
            Assert.Empty(leftovers);

            // Overwrite-copy and overwrite-move onto a read-only file should succeed.
            var roTargetFile = Path.Combine(_tempRoot, "readonly-target.txt");
            await File.WriteAllTextAsync(roTargetFile, "v1");
            File.SetAttributes(roTargetFile, File.GetAttributes(roTargetFile) | FileAttributes.ReadOnly);

            await File.WriteAllTextAsync(Path.Combine(_tempRoot, "source-copy.txt"), "v2");
            await provider.CopyAsync("/source-copy.txt", "/readonly-target.txt", ConflictResolution.Overwrite);
            Assert.Equal("v2", await File.ReadAllTextAsync(roTargetFile));

            File.SetAttributes(roTargetFile, File.GetAttributes(roTargetFile) | FileAttributes.ReadOnly);
            await File.WriteAllTextAsync(Path.Combine(_tempRoot, "source-move.txt"), "v3");
            await provider.MoveAsync("/source-move.txt", "/readonly-target.txt", ConflictResolution.Overwrite);
            Assert.Equal("v3", await File.ReadAllTextAsync(roTargetFile));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(_tempRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                }
                catch
                {
                    // Ignore cleanup errors.
                }
            }
        }
    }

    private static bool TryCreateDirectorySymbolicLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (
            ex is UnauthorizedAccessException
            or IOException
            or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateFileSymbolicLink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (
            ex is UnauthorizedAccessException
            or IOException
            or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        if (TryCreateDirectorySymbolicLink(linkPath, targetPath))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            proc?.WaitForExit(5000);
            return proc is not null && proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    // ---- DeleteAsync & Recycle Bin tests ----

    [Fact]
    public async Task DeleteAsync_PermanentDeleteHandlesFilesEmptyAndNonEmptyDirectories()
    {
        var provider = CreateProvider();
        await provider.CreateDirectoryAsync("/Dir");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Dir", "item.txt"), "data");

        // Non-recursive delete of non-empty directory fails with DirectoryNotEmpty
        var notEmptyEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.DeleteAsync("/Dir", new DeleteOptions { Recursive = false, UseRecycleBin = false }));
        Assert.Equal(StorageErrorCode.DirectoryNotEmpty, notEmptyEx.ErrorCode);

        // Recursive permanent delete succeeds
        await provider.DeleteAsync("/Dir", new DeleteOptions { Recursive = true, UseRecycleBin = false });
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "Dir")));

        // Missing path throws PathNotFound
        var missingEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.DeleteAsync("/Dir", new DeleteOptions { Recursive = true, UseRecycleBin = false }));
        Assert.Equal(StorageErrorCode.PathNotFound, missingEx.ErrorCode);
    }

    [Fact]
    public async Task MappedDrive_RejectsRecycleRequestsWithoutPermanentFallback()
    {
        var shell = new FakeLocalShellFileOperations(supportsRecycleBin: true);
        var provider = CreateProvider(shellOperations: shell);
        Assert.True((await provider.GetVolumeInfoAsync()).Capabilities.SupportsRecycleBin);
        provider.UpdateSnapshot(provider.CurrentSnapshot with { DriveType = LocalDriveType.Network });
        Assert.False(provider.Capabilities.SupportsRecycleBin);
        Assert.False((await provider.GetVolumeInfoAsync()).Capabilities.SupportsRecycleBin);

        var file = Path.Combine(_tempRoot, "keep.txt");
        await File.WriteAllTextAsync(file, "keep");
        var error = await Assert.ThrowsAsync<StorageException>(() =>
            provider.DeleteAsync("/keep.txt", new DeleteOptions { UseRecycleBin = true }));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, error.ErrorCode);
        Assert.True(File.Exists(file));
        Assert.Empty(shell.RecycledPaths);
        Assert.Empty(shell.PermanentlyDeletedPaths);
    }

    [Fact]
    public async Task DeleteAsync_UseRecycleBinDelegatesToShellServiceAndRespectsCapability()
    {
        var fakeShell = new FakeLocalShellFileOperations(supportsRecycleBin: true);
        var provider = CreateProvider(shellOperations: fakeShell);
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "trash-me.txt"), "recycle");

        Assert.True(provider.Capabilities.SupportsRecycleBin);

        await provider.DeleteAsync("/trash-me.txt", new DeleteOptions { Recursive = true, UseRecycleBin = true });
        Assert.Single(fakeShell.RecycledPaths);
        Assert.EndsWith("trash-me.txt", fakeShell.RecycledPaths[0], StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "trash-me.txt")));

        // When SupportsRecycleBin is false, UseRecycleBin throws UnsupportedOperation
        var unsupportedShell = new FakeLocalShellFileOperations(supportsRecycleBin: false);
        var unsupportedProvider = CreateProvider(shellOperations: unsupportedShell);
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "stay.txt"), "keep");

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            unsupportedProvider.DeleteAsync("/stay.txt", new DeleteOptions { UseRecycleBin = true }));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, ex.ErrorCode);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "stay.txt")));
    }

    [Fact]
    public async Task OpenWriteAndReadAsync_RoundTripsFileContents()
    {
        var provider = CreateProvider();
        await using (var writeStream = await provider.OpenWriteAsync("/stream.txt", new WriteFileOptions { Overwrite = true }))
        {
            var payload = Encoding.UTF8.GetBytes("filer-stream-test");
            await writeStream.WriteAsync(payload);
        }

        await using var readStream = await provider.OpenReadAsync("/stream.txt");
        using var reader = new StreamReader(readStream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        Assert.Equal("filer-stream-test", text);
    }

    // ---- BridgeDispatcher RPC integration tests ----

    [Fact]
    public async Task BridgeDispatcher_ExposesCopyAndRecycleBinRpcMethods()
    {
        var fakeShell = new FakeLocalShellFileOperations(supportsRecycleBin: true);
        var registry = new StorageRegistry();
        var provider = CreateProvider("vol-local-c", shellOperations: fakeShell);
        registry.Register(provider);

        using var dispatcher = new BridgeDispatcher(
            storageRegistry: registry,
            shellFileOperations: fakeShell);

        // 1. Create directory via RPC
        var createRes = await dispatcher.DispatchAsync(new RpcRequest
        {
            Method = "storage.createDirectory",
            Params = JsonSerializer.SerializeToElement(new { volumeId = "vol-local-c", path = "/Work" }),
        });
        Assert.Null(createRes.Error);

        // 2. Create file & copy via RPC
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Work", "demo.txt"), "rpc-copy");
        var copyRes = await dispatcher.DispatchAsync(new RpcRequest
        {
            Method = "storage.copy",
            Params = JsonSerializer.SerializeToElement(new
            {
                source = new { volumeId = "vol-local-c", path = "/Work/demo.txt" },
                destination = new { volumeId = "vol-local-c", path = "/Work/demo.txt" },
                conflictResolution = "keepBoth",
            }),
        });
        Assert.Null(copyRes.Error);
        var copiedNode = Assert.IsType<FileNodeDto>(copyRes.Result);
        Assert.Equal("/Work/demo (2).txt", copiedNode.Path);

        // 3. Delete to Recycle Bin via RPC
        var delRes = await dispatcher.DispatchAsync(new RpcRequest
        {
            Method = "storage.delete",
            Params = JsonSerializer.SerializeToElement(new
            {
                volumeId = "vol-local-c",
                path = "/Work/demo (2).txt",
                recursive = true,
                useRecycleBin = true,
            }),
        });
        Assert.Null(delRes.Error);
        Assert.Single(fakeShell.RecycledPaths);

        // 4. Query, open, and empty Recycle Bin via RPC
        var infoRes = await dispatcher.DispatchAsync(new RpcRequest { Method = "storage.getRecycleBinInfo" });
        Assert.Null(infoRes.Error);
        var info = Assert.IsType<RecycleBinInfoDto>(infoRes.Result);
        Assert.True(info.Supported);
        Assert.Equal(1, info.ItemCount);

        var openRes = await dispatcher.DispatchAsync(new RpcRequest { Method = "storage.openRecycleBin" });
        Assert.Null(openRes.Error);
        Assert.Equal(1, fakeShell.OpenRecycleBinCalls);

        var emptyRes = await dispatcher.DispatchAsync(new RpcRequest { Method = "storage.emptyRecycleBin" });
        Assert.Null(emptyRes.Error);
        Assert.Equal(1, fakeShell.EmptyRecycleBinCalls);

        var afterEmptyRes = await dispatcher.DispatchAsync(new RpcRequest { Method = "storage.getRecycleBinInfo" });
        var afterEmpty = Assert.IsType<RecycleBinInfoDto>(afterEmptyRes.Result);
        Assert.Equal(0, afterEmpty.ItemCount);
    }

    [Fact]
    public async Task RecycleBinRpc_RequiresConfirmationAndOpaqueUniqueIds_AndNeverDeletesByPath()
    {
        var shell = new FakeLocalShellFileOperations(true);
        using var dispatcher = new BridgeDispatcher(shellFileOperations: shell);
        var listed = await dispatcher.DispatchAsync(new RpcRequest { Method = "shell.listRecycleBinItems" });
        Assert.Null(listed.Error);
        var items = Assert.IsAssignableFrom<IReadOnlyList<RecycleBinItemDto>>(listed.Result);
        var ids = items.Select(i => i.Id).ToArray();
        Assert.Equal(2, ids.Distinct().Count());
        Assert.Equal(items[0].OriginalPath, items[1].OriginalPath);

        Task<RpcResponse> Run(string action, string[] selection, bool confirmed = true) =>
            dispatcher.DispatchAsync(new RpcRequest
            {
                Method = "shell." + action + "RecycleBinItems",
                Params = JsonSerializer.SerializeToElement(new { ids = selection, confirmed }),
            });

        Assert.NotNull((await Run("delete", ids, false)).Error);
        Assert.NotNull((await Run("restore", ids, false)).Error);
        Assert.NotNull((await Run("delete", [])).Error);
        Assert.NotNull((await Run("delete", [ids[0], ids[0]])).Error);
        Assert.NotNull((await Run("delete", [ids[0], @"C:\data\report.txt"])).Error);
        Assert.Empty(shell.ShellRestores);
        Assert.Empty(shell.ShellDeletes);

        Assert.Null((await Run("restore", [ids[0]])).Error);
        Assert.Null((await Run("delete", ids)).Error);
        Assert.Equal([ids[0]], shell.ShellRestores);
        Assert.Equal(ids, shell.ShellDeletes);
        Assert.Empty(shell.PermanentlyDeletedPaths);
        Assert.Equal(0, shell.EmptyRecycleBinCalls);
    }

    [Fact]
    public void RecycleBinSelection_RejectsStaleOrAmbiguousIdsAndRestoreCollisionsBeforeAnyAction()
    {
        var path = Path.Combine(_tempRoot, "report.txt");
        var a = new RecycleBinItemDto(new string('A', 64), "report.txt", path, null, 42, false, null);
        var b = a with { Id = new string('B', 64) };
        var selected = RecycleBinSelection.Validate([a.Id, b.Id]);
        Assert.Throws<StorageException>(() => RecycleBinSelection.CheckTargets([a], selected, false));
        Assert.Throws<StorageException>(() => RecycleBinSelection.CheckTargets([a, a], selected, false));
        RecycleBinSelection.CheckTargets([a, b], selected, false);
        var duplicate = Assert.Throws<StorageException>(() => RecycleBinSelection.CheckTargets([a, b], selected, true));
        Assert.Equal(StorageErrorCode.AlreadyExists, duplicate.ErrorCode);

        var single = RecycleBinSelection.Validate([a.Id]);
        RecycleBinSelection.CheckTargets([a], single, true);
        var missing = a with { OriginalPath = Path.Combine(_tempRoot, "missing", a.Name) };
        Assert.Equal(StorageErrorCode.PathNotFound,
            Assert.Throws<StorageException>(() => RecycleBinSelection.CheckTargets([missing], single, true)).ErrorCode);
        File.WriteAllText(path, "do not overwrite");
        Assert.Equal(StorageErrorCode.AlreadyExists,
            Assert.Throws<StorageException>(() => RecycleBinSelection.CheckTargets([a], single, true)).ErrorCode);
        Assert.Equal("do not overwrite", File.ReadAllText(path));
    }

    [Fact]
    public void RecycleBinItems_UnsupportedOffWindows()
    {
        if (OperatingSystem.IsWindows()) return;
        var shell = WindowsShellFileOperations.Instance;
        Assert.Equal(StorageErrorCode.UnsupportedOperation,
            Assert.Throws<StorageException>(() => shell.ListRecycleBinItems()).ErrorCode);
        Assert.Throws<StorageException>(() => shell.RestoreRecycleBinItems([new string('A', 64)]));
        Assert.Throws<StorageException>(() => shell.DeleteRecycleBinItemsPermanently([new string('A', 64)]));
    }

    [WindowsRecycleBinFact]
    public void WindowsRecycleBin_RestoreAndDiscardOnlyOwnDisposableItems()
    {
        // Opt-in on an isolated Windows test account with a local, recycle-enabled TEMP.
        // Never empty the bin. Only select the exact paths created by this test.
        var shell = WindowsShellFileOperations.Instance;
        var keep = Path.Combine(_tempRoot, $"restore-{Guid.NewGuid():N}.txt");
        var discard = Path.Combine(_tempRoot, $"discard-{Guid.NewGuid():N}");
        File.WriteAllText(keep, "restore me");
        Directory.CreateDirectory(discard);
        File.WriteAllText(Path.Combine(discard, "sample.txt"), "temporary");
        shell.MoveToRecycleBin(keep);
        shell.MoveToRecycleBin(discard);

        var items = shell.ListRecycleBinItems();
        var file = Assert.Single(items, i => string.Equals(i.OriginalPath, keep, StringComparison.OrdinalIgnoreCase));
        var folder = Assert.Single(items, i => string.Equals(i.OriginalPath, discard, StringComparison.OrdinalIgnoreCase));
        Assert.True(folder.IsFolder);
        Assert.False(file.IsFolder);
        Assert.NotNull(file.DeletedAtUtc);
        Assert.True(file.SizeBytes > 0);
        shell.RestoreRecycleBinItems([file.Id]);
        Assert.Equal("restore me", File.ReadAllText(keep));
        shell.DeleteRecycleBinItemsPermanently([folder.Id]);
        Assert.DoesNotContain(shell.ListRecycleBinItems(), i => i.Id == folder.Id || i.Id == file.Id);
    }

    private sealed class WindowsRecycleBinFactAttribute : FactAttribute
    {
        public WindowsRecycleBinFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("FILER_RUN_WINDOWS_RECYCLE") != "1")
                Skip = "Requires an isolated Windows test account and FILER_RUN_WINDOWS_RECYCLE=1.";
        }
    }

    private sealed class FakeLocalShellFileOperations : ILocalShellFileOperations
    {
        public FakeLocalShellFileOperations(bool supportsRecycleBin)
        {
            SupportsRecycleBin = supportsRecycleBin;
        }

        public bool SupportsRecycleBin { get; }
        public List<string> RecycledPaths { get; } = new();
        public List<string> PermanentlyDeletedPaths { get; } = new();
        public int OpenRecycleBinCalls { get; private set; }
        public int EmptyRecycleBinCalls { get; private set; }
        private long _recycledBytes;
        public List<string> ShellDeletes { get; } = new();
        public List<string> ShellRestores { get; } = new();

        public IReadOnlyList<RecycleBinItemDto> ListRecycleBinItems() =>
        [
            new(new string('A', 64), "report.txt", @"C:\data\report.txt", DateTimeOffset.UtcNow, 42, false, "Text"),
            new(new string('B', 64), "report.txt", @"C:\data\report.txt", DateTimeOffset.UtcNow, 84, false, "Text"),
        ];

        public void RestoreRecycleBinItems(IReadOnlyList<string> ids) => ShellRestores.AddRange(ids);
        public void DeleteRecycleBinItemsPermanently(IReadOnlyList<string> ids) => ShellDeletes.AddRange(ids);

        public void MoveToRecycleBin(string nativePath)
        {
            if (!SupportsRecycleBin)
            {
                throw new StorageException(StorageErrorCode.UnsupportedOperation, "Recycle bin not supported.");
            }

            if (File.Exists(nativePath))
            {
                _recycledBytes += new FileInfo(nativePath).Length;
                File.Delete(nativePath);
            }
            else if (Directory.Exists(nativePath))
            {
                Directory.Delete(nativePath, recursive: true);
            }

            RecycledPaths.Add(nativePath);
        }

        public void DeletePermanently(string nativePath, bool recursive)
        {
            WindowsShellFileOperations.Instance.DeletePermanently(nativePath, recursive);
            PermanentlyDeletedPaths.Add(nativePath);
        }

        public RecycleBinInfoDto GetRecycleBinInfo() => new()
        {
            Supported = SupportsRecycleBin,
            ItemCount = RecycledPaths.Count,
            TotalBytes = _recycledBytes,
        };

        public void OpenRecycleBin()
        {
            OpenRecycleBinCalls += 1;
        }

        public void EmptyRecycleBin()
        {
            EmptyRecycleBinCalls += 1;
            RecycledPaths.Clear();
            _recycledBytes = 0;
        }

        public void OpenWithDefaultApp(string nativePath)
        {
        }

        public void RevealInExplorer(string nativePath)
        {
        }
    }
}
