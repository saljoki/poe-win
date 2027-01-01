using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

internal sealed record DesktopProviderNotice(string Provider, string Note, bool CanEnroll = false,
    [property: JsonIgnore] Func<string, bool>? CanCorrect = null);

internal sealed class DesktopProviderEnrollment(string applicationDirectory, string operatorSid)
{
    const int MaxConfigurationBytes = 16 * 1024;
    internal const string ClientDefaultModel = "client-default";

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        MaxDepth = 5, Converters = { new JsonStringEnumConverter<NativeFamily>(allowIntegerValues: false) }
    };

    internal sealed record Configuration(string Executable, string ModelId, AttendedAuthorization? Authorization);

    internal (DesktopSeatEnrollment[] Seats, DesktopProviderNotice[] Notices, string? Directory) Load(AttendedApproval approval)
    {
        var seats = new List<DesktopSeatEnrollment>();
        var notices = new List<DesktopProviderNotice>();
        string? directory = null;
        foreach (var family in new[] { NativeFamily.Claude, NativeFamily.Codex })
        {
            string name = family.ToString().ToLowerInvariant();
            string provider = family.ToString();
            try
            {
                directory ??= DesktopSession.PrivateChild(applicationDirectory, "Providers");
                var file = new FileInfo(Path.Combine(directory, name + ".json"));
                // Check attributes rather than Exists, which also returns false when access is denied.
                try { _ = File.GetAttributes(file.FullName); }
                catch (FileNotFoundException)
                {
                    if (file.LinkTarget is not null) throw new UnauthorizedAccessException();
                    notices.Add(new(provider, "Choose the installed client executable to enroll this reviewer.", true));
                    continue;
                }

                var bytes = ReadPrivate(file);
                var config = Parse(bytes, family);
                string fingerprint = Fingerprint(bytes);
                var key = SeatHoldKey.Create(family == NativeFamily.Claude ? NativeSeatProvider.Claude : NativeSeatProvider.Codex, operatorSid);
                var records = DesktopSession.PrivateChild(applicationDirectory, "SeatHolds");
                var hold = OpenHold(records, key);
                var registration = new AgentRegistration(Identity("agent", key.Id), Identity("provider", key.Id), config.ModelId,
                    [Capability.StructuredResponse], "attended." + name, true, Entitlement.Permitted);
                var seat = AttendedSeats.Create(new(family, registration.AgentId, registration.ProviderId, registration.ModelId,
                    config.Executable, config.Authorization), hold,
                    (request, ct) => request.AgentId == registration.AgentId ? approval(request, ct) : ValueTask.FromResult(false),
                    SecretScan.Matches);
                seats.Add(new(seat, registration, fingerprint, () => IsCurrent(file.FullName, fingerprint),
                    new NativeSeatAccount(seat, records, TimeProvider.System)));
                // Only the exact, still-unapproved selection observed at startup may be corrected.
                if (config.Authorization is null)
                    notices.Add(new(provider, $"To correct the {provider} path, locate the installed client again.",
                        true, path => IsCurrent(path, fingerprint)));
            }
            catch (Exception error) when (ConfigurationError(error))
            {
                notices.Add(new(provider, "The local enrollment or its usage record could not be verified. Check the desktop enrollment instructions."));
            }
        }
        return ([.. seats], [.. notices], directory);
    }

    internal static Configuration Parse(byte[] bytes, NativeFamily family)
    {
        if (bytes.Length is 0 or > MaxConfigurationBytes) throw new InvalidDataException();
        var config = JsonSerializer.Deserialize<Configuration>(bytes, Json) ?? throw new InvalidDataException();
        // The fixed provider invocation uses the client's default. An enrollment cannot select or identify a named model.
        if (config.ModelId != ClientDefaultModel || config.Authorization is { } authorization &&
            (authorization.Family != family || !Enum.IsDefined(authorization.Family)) ||
            !LocalExecutable(config.Executable, family) ||
            SecretScan.Matches(Encoding.UTF8.GetString(bytes)))
            throw new InvalidDataException();
        return config;
    }

    internal static bool LocalExecutable(string path, NativeFamily family)
    {
        // Configuration names only a fully qualified drive-letter path. The seat independently verifies its
        // executable shape, audited digest and fixed-disk containment before any launch.
        string name = family == NativeFamily.Claude ? "claude.exe" : "codex.exe";
        if (path.Length is < 4 or > 1024 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':') || path.IndexOfAny(['/', '*', '?', '"', '<', '>', '|']) >= 0 ||
            path.Any(char.IsControl) || !path.EndsWith("\\" + name, StringComparison.OrdinalIgnoreCase))
            return false;
        return path[3..].Split('\\').All(component =>
            component.Length > 0 && !component.EndsWith('.') && !component.EndsWith(' '));
    }

    static Guid Identity(string kind, string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes("desktop-attended-" + kind + ":" + key)).AsSpan(0, 16));

    static string Fingerprint(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    bool IsCurrent(string path, string fingerprint)
    {
        try { return Fingerprint(ReadPrivate(new FileInfo(path))) == fingerprint; }
        catch (Exception error) when (ConfigurationError(error)) { return false; }
    }

    byte[] ReadPrivate(FileInfo file)
    {
        var parent = file.Directory ?? throw new UnauthorizedAccessException();
        RoomsPilot.CheckPrivate(parent);
        RoomsPilot.CheckPrivate(file);
        if ((file.Attributes & FileAttributes.Directory) != 0) throw new UnauthorizedAccessException();
        if (OperatingSystem.IsWindows() &&
            (file.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value != operatorSid)
            throw new UnauthorizedAccessException();
        using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > MaxConfigurationBytes) throw new InvalidDataException();
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }

    internal static SeatUsageHoldFile OpenHold(string directory, SeatHoldKey key)
    {
        var marker = new FileInfo(Path.Combine(directory, key.Id + ".enrolled"));
        var record = new FileInfo(Path.Combine(directory, key.Id + ".hold.json"));
        RoomsPilot.CheckPrivate(new DirectoryInfo(directory));
        bool Existing(FileInfo file)
        {
            try { _ = File.GetAttributes(file.FullName); }
            catch (FileNotFoundException)
            {
                if (file.LinkTarget is not null) throw new UnauthorizedAccessException();
                return false;
            }
            if ((file.Attributes & FileAttributes.Directory) != 0) throw new UnauthorizedAccessException();
            RoomsPilot.CheckPrivate(file);
            return true;
        }

        bool enrolled = Existing(marker);
        bool hasRecord = Existing(record);
        bool hasLock = Existing(new(record.FullName + ".lock"));
        bool hasTemporary = Existing(new(record.FullName + ".tmp"));
        if (!enrolled)
        {
            if (hasRecord || hasLock || hasTemporary) throw new UnauthorizedAccessException();
            // Mark first. If initialization is interrupted, the missing record remains held on restart.
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var created = new FileStream(marker.FullName, options)) created.Flush(true);
            SeatUsageHoldFile.Initialize(directory, key);
        }
        return SeatUsageHoldFile.Open(directory, key);
    }

    static bool ConfigurationError(Exception error) =>
        error is UnauthorizedAccessException or IOException or InvalidDataException or JsonException or ArgumentException or ContractException or
            System.Security.SecurityException or InvalidOperationException;
}
