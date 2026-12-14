using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Filer.Host.Updates;

/// <summary>
/// A normal per-user install remains the bootstrap and recovery copy. A slot is
/// eligible for activation only after a verified installation and a healthy UI.
/// Neither a command line nor a marker can supply an executable path.
/// </summary>
internal sealed class RestartLayout(string root, Func<string, string?>? readProductVersion = null)
{
    internal const string DirectoryName = ".filer-versions";
    internal const string Executable = "Filer.Desktop.exe";
    internal const string TrialVariable = "FILER_RESTART_SLOT";
    internal const string Protocol = "Filer Setup (restart-v1)";
    internal sealed record Slot(string Id, string Version, string? Previous);

    private readonly Func<string, string?> _readVersion =
        readProductVersion ?? (path => FileVersionInfo.GetVersionInfo(path).ProductVersion);

    public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private string Versions => Path.Combine(Root, DirectoryName);
    private string Active => Path.Combine(Versions, "active.json");
    private string Pending => Path.Combine(Versions, "pending.json");
    public string Bootstrap => Path.Combine(Root, Executable);
    public string? InterruptedVersion => Read(Pending)?.Version;

    internal static string InstallationRoot(string runningDirectory)
    {
        var dir = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(runningDirectory)));
        return ValidId(dir.Name) && dir.Parent?.Name == DirectoryName && dir.Parent.Parent is { } root
            ? root.FullName : dir.FullName;
    }

    private static bool ValidId(string? id) =>
        id is { Length: 32 } && Guid.TryParseExact(id, "N", out _);

    private static bool Regular(FileSystemInfo entry) =>
        entry.Exists && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

    internal static bool SafePath(string directory)
    {
        for (var dir = new DirectoryInfo(directory); dir is not null; dir = dir.Parent)
        {
            if (!Regular(dir)) return false;
        }
        return true;
    }

    public bool IsSupportedBase()
    {
        var marker = Path.Combine(Root, "restart-layout.txt");
        return SafePath(Root) && Regular(new FileInfo(Bootstrap)) &&
            Regular(new FileInfo(marker)) && File.ReadAllText(marker) == "restart-v1" &&
            (!Directory.Exists(Versions) || Regular(new DirectoryInfo(Versions)));
    }

    private Slot? Read(string path)
    {
        try
        {
            if (!Regular(new DirectoryInfo(Versions)) || !Regular(new FileInfo(path)) ||
                new FileInfo(path).Length > 1024) return null;
            var slot = JsonSerializer.Deserialize<Slot>(File.ReadAllBytes(path));
            return slot is not null && ValidId(slot.Id) && ValidVersion(slot.Version) ? slot : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static bool ValidVersion(string? value) =>
        value is { Length: <= 80 } && Regex.IsMatch(value, @"\A\d+\.\d+\.\d+(-pre\.g[0-9a-f]{6}|-release\.g[0-9a-f]{12})?\z");

    public string SlotDirectory(Slot slot) => ValidId(slot.Id) ? Path.Combine(Versions, slot.Id)
        : throw new InvalidDataException("更新目录无效。");

    public string? ActiveExecutable() => IsSupportedBase() && Read(Active) is { } active ? Resolve(active) : null;

    public string? Resolve(Slot slot)
    {
        var dir = SlotDirectory(slot);
        var entry = Path.Combine(dir, Executable);
        var dll = Path.Combine(dir, "Filer.Desktop.dll");
        var dist = Path.Combine(dir, "dist");
        if (!SafePath(dir) || !Regular(new FileInfo(entry)) || !Regular(new FileInfo(dll)) ||
            !Regular(new DirectoryInfo(dist)) || !Regular(new FileInfo(Path.Combine(dist, "index.html"))))
            return null;
        // A valid entry point must not lead through a junction to a different runtime or frontend.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0,
            IgnoreInaccessible = false };
        foreach (var item in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options))
            if (!Regular(item)) return null;
        return _readVersion(dll)?.Split('+')[0] == slot.Version ? entry : null;
    }

    public FileStream Begin(string version, out Slot slot)
    {
        if (!ValidVersion(version) || !IsSupportedBase()) throw new InvalidDataException("当前安装不支持重启更新。");
        Directory.CreateDirectory(Versions);
        if (!SafePath(Versions)) throw new InvalidDataException("更新目录不安全。");
        var lease = new FileStream(Path.Combine(Versions, "restart.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
        try
        {
            slot = new Slot(Guid.NewGuid().ToString("N"), version, Read(Active)?.Id);
            var temp = Path.Combine(Versions, slot.Id + ".tmp");
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, slot);
                output.Flush(flushToDisk: true);
            }
            // Pending is never a launch target. An interrupted attempt only blocks automatic retry.
            File.Move(temp, Pending, overwrite: true);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal bool IsPending(Slot slot) => Read(Pending) == slot;
    internal Slot? PendingSlot => Read(Pending);
    internal string? ActiveVersion => Read(Active)?.Version;

    // Called only by the coordinator holding the restart lease after the relevant
    // processes have exited. Keep pending.json to suppress same-version retries.
    internal void DiscardFailedPayload(Slot slot)
    {
        try
        {
            if (!IsPending(slot)) return;
            var active = Read(Active);
            if (active?.Id == slot.Id || active?.Previous == slot.Id) return;

            var dir = SlotDirectory(slot);
            if (!SafePath(dir)) return;
            var directories = new Stack<DirectoryInfo>();
            directories.Push(new DirectoryInfo(dir));
            while (directories.TryPop(out var parent))
            {
                // Inspect each entry before descending: a reparse point must
                // never steer failure cleanup outside the abandoned directory.
                foreach (var entry in parent.EnumerateFileSystemInfos())
                {
                    if (!Regular(entry)) return;
                    if (entry is DirectoryInfo child) directories.Push(child);
                }
            }
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public bool Confirm(string runningDirectory, string version, string? trial, bool pruneOldSlots = true)
    {
        var slot = Read(Pending);
        if (!IsSupportedBase() || slot is null || slot.Id != trial || slot.Version != version ||
            !string.Equals(SlotDirectory(slot), Path.TrimEndingDirectorySeparator(Path.GetFullPath(runningDirectory)),
                StringComparison.OrdinalIgnoreCase) || Resolve(slot) is null)
            return false;

        var previous = Read(Active);
        if (previous?.Id != slot.Previous) return false;
        File.Move(Pending, Active, overwrite: true);

        // Keep the bootstrap, active and previous version. Never delete an arbitrary marker path.
        if (pruneOldSlots && previous?.Previous is { } obsolete && ValidId(obsolete) &&
            obsolete != slot.Id && obsolete != previous.Id)
        {
            try
            {
                var old = Path.Combine(Versions, obsolete);
                if (SafePath(old)) Directory.Delete(old, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return true;
    }
}
