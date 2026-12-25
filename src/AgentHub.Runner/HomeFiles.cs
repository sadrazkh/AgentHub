using System.Formats.Tar;
using System.Text;

namespace AgentHub.Runner;

/// <summary>
/// Files the runner puts into a created container through Docker's archive API, before it starts.
/// Docker resolves paths inside the container, so a symlink planted in the home cannot lead a write to the host;
/// writing to the bind mounted folder from here, as root, could.
/// </summary>
public static class HomeFiles
{
    /// <summary>For /home/dev.</summary>
    public static Stream Key(int uid, string key) => Tar(uid,
        (".agenthub/", null, Mode.Private | UnixFileMode.UserExecute),
        (".agenthub/key", key, Mode.Private));

    /// <summary>For /var/lib: the image reads extra accounts from here, so git, ssh and shells know the user's name.</summary>
    public static Stream Account(int uid) => Tar(0,
        ("extrausers/", null, Mode.Public | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute),
        ("extrausers/passwd", $"dev:x:{uid}:{uid}:dev:{WorkspaceContainer.Home}:/bin/bash\n", Mode.Public),
        ("extrausers/group", $"dev:x:{uid}:\n", Mode.Public));

    private static class Mode
    {
        public const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        public const UnixFileMode Public = Private | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    }

    private static MemoryStream Tar(int owner, params (string Name, string? Text, UnixFileMode Mode)[] entries)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Ustar, leaveOpen: true))
            foreach (var (name, text, mode) in entries)
            {
                var entry = new UstarTarEntry(text is null ? TarEntryType.Directory : TarEntryType.RegularFile, name) { Uid = owner, Gid = owner, Mode = mode };
                if (text is not null) entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text));
                writer.WriteEntry(entry);
            }
        stream.Position = 0;
        return stream;
    }
}
