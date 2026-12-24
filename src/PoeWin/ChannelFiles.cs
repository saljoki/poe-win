using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Poe.Collaboration.Channels;
using Poe.Contracts;

namespace PoeWin;

// The operator's consent to send one message to one phone, once. The digest names the phone, the room's grant and the
// message with its text, so it fits nothing else and a new grant ends it. The host can only read it here: its own claim
// of the delivery is what uses the approval up.
internal sealed record ChannelApproval(Guid ApprovalId, string Digest, DateTimeOffset ExpiresUtc)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    // An expiry further away than an approval can last means a changed clock or file.
    internal bool Live(DateTimeOffset now) => ExpiresUtc > now && ExpiresUtc - now <= Lifetime;
    internal static string DigestOf(Destination destination, Guid grant, Message message) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { ChannelWorker.DestinationId(destination), grant.ToString("D"), message.RoomId.ToString("D"),
            message.MessageId.ToString("D"), message.Sequence.ToString(CultureInfo.InvariantCulture), message.Content })));
}

// A room one phone may use, under the short name typed on the phone. Allowing it again issues a new grant, so the
// creator must select the room again. A build without approvals refuses the member, so it is written only when there is one.
internal sealed record ChannelRoom(string Alias, Guid RoomId, Guid GrantId, bool Status, DateTimeOffset ExpiresUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChannelApproval? Approval = null);
internal sealed record ChannelEntry(ChannelEnrollmentRecord Enrollment, bool Paused, ImmutableArray<ChannelRoom> Rooms);

// rooms\channels.json. It holds no credential, but it does hold the creator's phone or Telegram ID.
internal sealed record ChannelSettings(int Version, ImmutableArray<ChannelEntry> Channels)
{
    internal const int MaxRooms = 16;
    // One Rooms account per channel. The alert bot and the chat agent are separate lanes with their own names.
    internal const string Account = "rooms";
    internal static readonly ChannelSettings Empty = new(1, []);
    static readonly Regex Alias = new(@"\A[a-z][a-z0-9-]{0,23}\z", RegexOptions.CultureInvariant);
    static readonly Regex Id = new(@"\A[1-9][0-9]{0,18}\z", RegexOptions.CultureInvariant);
    static readonly Regex Digest = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    internal ChannelEntry? Find(ChatChannel channel) => Channels.FirstOrDefault(c => c.Enrollment.Channel == channel);
    internal ChannelSettings With(ChatChannel channel, ChannelEntry? entry) =>
        this with { Channels = [.. Channels.Where(c => c.Enrollment.Channel != channel), .. entry is null ? [] : new[] { entry }] };

    internal ChannelSettings Validated()
    {
        bool ok = Version == 1 && !Channels.IsDefault && Channels.Length <= 2 && Channels.All(c => c is { Enrollment: not null } &&
            Enum.IsDefined(c.Enrollment.Channel) && c.Enrollment.Account == Account && c.Enrollment.InitialOffset >= 0 &&
            Id.IsMatch(c.Enrollment.AccountId ?? "") && Id.IsMatch(c.Enrollment.CreatorId ?? "") && c.Enrollment.AccountId != c.Enrollment.CreatorId &&
            !c.Rooms.IsDefault && c.Rooms.Length <= MaxRooms && c.Rooms.All(r => r is not null && Alias.IsMatch(r.Alias ?? "") &&
                r.RoomId != Guid.Empty && r.GrantId != Guid.Empty && r.ExpiresUtc.Offset == TimeSpan.Zero &&
                (r.Approval is not { } approval || approval.ApprovalId != Guid.Empty && Digest.IsMatch(approval.Digest ?? "") &&
                    approval.ExpiresUtc.Offset == TimeSpan.Zero)) &&
            c.Rooms.Select(r => r.Alias).Distinct().Count() == c.Rooms.Length &&
            c.Rooms.Select(r => r.RoomId).Distinct().Count() == c.Rooms.Length) &&
            Channels.Select(c => c.Enrollment.Channel).Distinct().Count() == Channels.Length;
        return ok ? this : throw new InvalidDataException("Invalid Rooms channel configuration.");
    }
}

// The files of the Rooms chat channels, all under the protected rooms folder. An administrator writes the configuration
// and the credentials, which the Rooms host account can only read. The host writes its own working state.
internal sealed class ChannelFiles
{
    const int MaxSettingsBytes = 16 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, Converters = { new JsonStringEnumConverter(null, false) }
    };
    readonly string rooms;
    readonly string? host;

    ChannelFiles(string rooms, string? host) { this.rooms = rooms; this.host = host; }

    internal static ChannelFiles ForHost(string rooms) => new(rooms, null);

    // For the rooms-channel commands. The rooms folder names the host: the one account it admits besides SYSTEM and
    // Administrators.
    internal static ChannelFiles ForAdministrator(string rooms)
    {
        if (!OperatingSystem.IsWindows()) return new(rooms, null);
        if (!Elevated()) throw new UnauthorizedAccessException("Run rooms-channel from an elevated console.");
        return new(rooms, HostAccount(new DirectoryInfo(rooms)));
    }

    internal string Pilot => Path.Combine(rooms, "pilot.json");
    internal string Settings => Path.Combine(rooms, "channels.json");
    internal string Lock => Path.Combine(rooms, "channels.lock");
    internal string Secrets => Path.Combine(rooms, "channel-secrets");
    internal string State => Path.Combine(rooms, "channels");
    internal string Health => Path.Combine(State, "health.json");
    internal string Cursor(ChatChannel channel) => Path.Combine(State, Name(channel) + ".cursor");
    internal string Store(ChatChannel channel) => Path.Combine(State, Name(channel) + ".db");
    internal string Receipts(ChatChannel channel) => Path.Combine(State, "receipts-" + Name(channel));
    internal static string Name(ChatChannel channel) => channel.ToString().ToLowerInvariant();

    internal void Check(FileSystemInfo item) => RoomsPilot.CheckPrivate(item, host);

    // The host obeys these files, so only SYSTEM and Administrators may change them; the host may read them. An owner can
    // always change the access rules, so the host may not own them either.
    internal void CheckControlled(FileSystemInfo item)
    {
        Check(item);
        if (OperatingSystem.IsWindows()) RequireAdministrators(item, ~(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize));
    }

    // The host may add folders to the rooms folder, but not remove or replace what an administrator put there.
    void CheckRooms()
    {
        var folder = new DirectoryInfo(rooms);
        Check(folder);
        if (OperatingSystem.IsWindows())
            RequireAdministrators(folder, FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);
    }

    [SupportedOSPlatform("windows")]
    static void RequireAdministrators(FileSystemInfo item, FileSystemRights withheld)
    {
        FileSystemSecurity acl = item is DirectoryInfo folder ? folder.GetAccessControl() : ((FileInfo)item).GetAccessControl();
        if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Administrative(owner) ||
            acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
                rule.AccessControlType == AccessControlType.Allow && !Administrative((SecurityIdentifier)rule.IdentityReference) &&
                (rule.FileSystemRights & withheld) != 0))
            throw new UnauthorizedAccessException("The Rooms channel files must be owned by Administrators, and the Rooms host may not change them or open channels.lock.");
    }

    [SupportedOSPlatform("windows")]
    static bool Administrative(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

    internal ChannelSettings Load()
    {
        CheckRooms();
        // Not File.Exists: a file that is present but cannot be opened must stop the caller.
        if (Read(Settings, MaxSettingsBytes, CheckControlled) is not { } bytes) return ChannelSettings.Empty;
        try { return (JsonSerializer.Deserialize<ChannelSettings>(bytes, Json) ?? ChannelSettings.Empty with { Version = 0 }).Validated(); }
        catch (JsonException) { throw new InvalidDataException("Invalid Rooms channel configuration."); }
    }

    internal void Save(ChannelSettings settings)
    {
        CheckRooms();
        Replace(Settings, JsonSerializer.SerializeToUtf8Bytes(settings.Validated(), Json), host);
    }

    // One change at a time, across processes: until the caller closes this file, no other command can save over what the
    // caller read. Windows closes it when a command ends, however it ends. Null when another command kept it all the while;
    // the wait is there so that a pause does not fail only because another change is being written.
    internal FileStream? Hold(TimeProvider clock)
    {
        CheckRooms();
        if (OperatorConsole.Present(Lock))
        {
            var file = new FileInfo(Lock);
            Check(file);
            // Opening it is taking it, so the host may not even read it.
            if (OperatingSystem.IsWindows()) RequireAdministrators(file, ~default(FileSystemRights));
        }
        long start = clock.GetTimestamp();
        while (true)
        {
            try
            {
                if (OperatingSystem.IsWindows()) return CreateFile(Lock, null, FileMode.OpenOrCreate);
                return new FileStream(Lock, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
            }
            catch (IOException) when (clock.GetElapsedTime(start) < TimeSpan.FromSeconds(10)) { Thread.Sleep(50); }
            catch (IOException) { return null; }
        }
    }

    // Null only when there is no such file.
    internal byte[]? Read(string path, int limit, Action<FileSystemInfo>? check = null)
    {
        try { _ = File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        (check ?? Check)(new FileInfo(path));
        SyntheticReport.RequireSingleLink(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length > limit) throw new InvalidDataException("A Rooms channel file is too large.");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    // Creates the credential and state folders, or checks the access of existing ones. Neither is ever loosened.
    internal void Prepare()
    {
        CheckRooms();
        foreach (string path in new[] { Secrets, State })
        {
            if (!Directory.Exists(path))
            {
                if (OperatingSystem.IsWindows())
                    CreateFolder(path, host ?? throw new UnauthorizedAccessException("Only an administrator can create the Rooms channel folders."),
                        path == Secrets ? FileSystemRights.ReadAndExecute : FileSystemRights.Modify);
                else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            if (path == Secrets) CheckControlled(new DirectoryInfo(path)); else Check(new DirectoryInfo(path));
        }
    }

    // Inside the state folder, so it takes that folder's access.
    internal void PrepareReceipts(ChatChannel channel)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Receipts(channel));
        else Directory.CreateDirectory(Receipts(channel), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // The new content is on disk before it takes the old file's place. reader is the one account that may read it besides
    // SYSTEM and Administrators; without one the file takes its folder's access.
    internal static void Replace(string path, byte[] content, string? reader = null)
    {
        string next = path + "." + Guid.NewGuid().ToString("N") + ".next";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var file = OperatingSystem.IsWindows() && reader is not null ? CreateFile(next, reader, FileMode.CreateNew) : new FileStream(next, options))
            {
                file.Write(content);
                file.Flush(true);
            }
            // An administrator's own account as owner would make the Rooms host refuse the file.
            if (OperatingSystem.IsWindows() && Elevated()) OwnByAdministrators(next);
            File.Move(next, path, true);
        }
        catch
        {
            try { File.Delete(next); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static bool Elevated()
    {
        using var user = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
    }

    [SupportedOSPlatform("windows")]
    internal static void OwnByAdministrators(string path)
    {
        var file = new FileInfo(path);
        var acl = file.GetAccessControl(AccessControlSections.Owner);
        acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        file.SetAccessControl(acl);
    }

    [SupportedOSPlatform("windows")]
    static void CreateFolder(string path, string host, FileSystemRights rights)
    {
        var acl = new DirectorySecurity();
        Restrict(acl, host, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        new DirectoryInfo(path).Create(acl);
    }

    [SupportedOSPlatform("windows")]
    static FileStream CreateFile(string path, string? reader, FileMode mode)
    {
        var acl = new FileSecurity();
        Restrict(acl, reader, FileSystemRights.Read, InheritanceFlags.None);
        return new FileInfo(path).Create(mode, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, acl);
    }

    [SupportedOSPlatform("windows")]
    static void Restrict(FileSystemSecurity acl, string? host, FileSystemRights rights, InheritanceFlags inheritance)
    {
        acl.SetAccessRuleProtection(true, false);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        acl.SetOwner(administrators);
        void Allow(SecurityIdentifier sid, FileSystemRights access) =>
            acl.AddAccessRule(new FileSystemAccessRule(sid, access, inheritance, PropagationFlags.None, AccessControlType.Allow));
        Allow(new(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        Allow(administrators, FileSystemRights.FullControl);
        if (host is not null) Allow(new(host), rights);
    }

    [SupportedOSPlatform("windows")]
    static string HostAccount(DirectoryInfo rooms)
    {
        var rules = rooms.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        var others = rules.Where(rule => !Administrative((SecurityIdentifier)rule.IdentityReference)).ToArray();
        // The commands go on to give this account access, so it must already be able to open the folder itself. A rule that
        // denies, or that applies only to what is inside, admits nobody.
        return rules.All(rule => rule.AccessControlType == AccessControlType.Allow) &&
            others.Select(rule => (SecurityIdentifier)rule.IdentityReference).Distinct().ToArray() is [var host] && IsUser(host) &&
            others.Any(rule => !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
                rule.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute))
            ? host.Value
            : throw new UnauthorizedAccessException("The rooms folder must admit exactly one user account, the Rooms host, besides SYSTEM and Administrators.");
    }

    // A group here would let every member read the credentials.
    [SupportedOSPlatform("windows")]
    static bool IsUser(SecurityIdentifier sid)
    {
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        int nameLength = 256, domainLength = 256;
        const int User = 1;
        return LookupAccountSid(null, bytes, new StringBuilder(nameLength), ref nameLength, new StringBuilder(domainLength), ref domainLength, out int use) &&
            use == User;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "LookupAccountSidW")]
    static extern bool LookupAccountSid(string? system, byte[] sid, StringBuilder name, ref int nameLength, StringBuilder domain, ref int domainLength, out int use);
}
