using System.Runtime.InteropServices;
using AgentHub.Core.Workspaces;

namespace AgentHub.Runner;

public interface IHomeStore
{
    /// <summary>Creates DATA/workspaces/{username}/home, owned by the user. An existing home is left as it is.</summary>
    void Ensure(string username, int uid);
}

public sealed partial class HomeStore(RunnerOptions options) : IHomeStore
{
    public void Ensure(string username, int uid)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        // Owned by root and closed to others, so nobody but the container's own mount reaches a home.
        var folder = Path.Combine(options.WorkspacesDir, username);
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var home = Path.Combine(folder, "home");
        if (Directory.Exists(home)) return;
        var fresh = Path.Combine(folder, ".home-new");
        Directory.CreateDirectory(fresh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (Lchown(fresh, (uint)uid, (uint)uid) != 0)
            throw new RunnerException("docker_error", $"تعیین مالک پوشهٔ فضای کار ناموفق بود (errno {Marshal.GetLastPInvokeError()}).");
        Directory.Move(fresh, home);
    }

    [LibraryImport("libc", EntryPoint = "lchown", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Lchown(string path, uint owner, uint group);
}
