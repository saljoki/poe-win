using System.Buffers.Text;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PoeWin;

// Authority for this mapping is the independently provisioned Rooms enrollment.
internal sealed class ProjectMemoryDeployment
{
    internal const string FileName = "project-memory-enrollment.json";
    internal const string ContentFolder = "project-memory-content";
    internal const string ControlFolder = "project-memory-control";
    internal const int MaxEnrollmentBytes = 4096;
    const string VmIdUri = "http://169.254.169.254/metadata/instance/compute/vmId?api-version=2021-02-01&format=text";

    sealed record Enrollment(int Version, string Deployment, string VmId, string SystemAssignedPrincipalId, string Lineage, string Account, string Container,
        string Slot, bool SupervisedUtc, bool WritersFenced, bool ControlsOutsideContentRestore);

    static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 2
    };

    internal Guid VmId { get; }
    internal Guid SystemAssignedPrincipalId { get; }
    internal Guid Lineage { get; }
    internal string Account { get; }
    internal string Container { get; }
    internal Guid Slot { get; }
    internal string ContentDirectory { get; }
    internal string ControlDirectory { get; }

    ProjectMemoryDeployment(Enrollment enrollment, string content, string controls)
    {
        if (enrollment.Version != 1 || enrollment.Deployment != "azure-vm-system-assigned" ||
            !enrollment.SupervisedUtc || !enrollment.WritersFenced || !enrollment.ControlsOutsideContentRestore ||
            !Regex.IsMatch(enrollment.Account, @"\A[a-z0-9]{3,24}\z") ||
            enrollment.Container.Length is < 3 or > 63 || !Regex.IsMatch(enrollment.Container, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
            throw InvalidEnrollment();
        VmId = EnrolledId(enrollment.VmId);
        SystemAssignedPrincipalId = EnrolledId(enrollment.SystemAssignedPrincipalId);
        Lineage = EnrolledId(enrollment.Lineage);
        Slot = EnrolledId(enrollment.Slot);
        Account = enrollment.Account;
        Container = enrollment.Container;
        ContentDirectory = content;
        ControlDirectory = controls;
    }

    static Guid EnrolledId(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value ? id : throw InvalidEnrollment();

    static InvalidDataException InvalidEnrollment() => new("Invalid project memory deployment enrollment.");

    internal static ProjectMemoryDeployment Read(string roomsRoot)
    {
        if (!Path.IsPathFullyQualified(roomsRoot)) throw InvalidEnrollment();
        if (OperatingSystem.IsWindows() && (!char.IsAsciiLetter(roomsRoot[0]) || roomsRoot[1] != ':' ||
            roomsRoot.AsSpan(2).Contains(':') || new DriveInfo(roomsRoot[..2]).DriveType != DriveType.Fixed))
            throw new UnauthorizedAccessException("Project memory requires a local fixed volume.");

        var root = new DirectoryInfo(roomsRoot);
        RequirePrivateDirectory(root);
        var file = new FileInfo(Path.Combine(root.FullName, FileName));
        if (!file.Exists) throw new FileNotFoundException("Project memory enrollment is missing.", file.FullName);
        RoomsPilot.CheckPrivate(file);
        using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = input.Length;
        if (length is < 1 or > MaxEnrollmentBytes) throw InvalidEnrollment();
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw InvalidEnrollment();
        Enrollment enrollment;
        try { enrollment = JsonSerializer.Deserialize<Enrollment>(bytes, Format) ?? throw InvalidEnrollment(); }
        catch (JsonException) { throw InvalidEnrollment(); }

        var content = new DirectoryInfo(Path.Combine(root.FullName, ContentFolder));
        var controls = new DirectoryInfo(Path.Combine(root.FullName, ControlFolder));
        var deployment = new ProjectMemoryDeployment(enrollment, content.FullName, controls.FullName);
        RequirePrivateDirectory(content);
        RequirePrivateDirectory(controls);
        return deployment;
    }

    static void RequirePrivateDirectory(DirectoryInfo directory)
    {
        if (!directory.Exists) throw new DirectoryNotFoundException("Project memory requires preprovisioned private directories.");
        RoomsPilot.CheckPrivate(directory);
    }

    internal async Task VerifyVmAsync(CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Project memory requires an enrolled Windows Azure VM.");
        using var handler = AzureBlobMemoryWitness.PrivateTransport();
        await VerifyVmAsync(handler, TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
    }

    internal async Task VerifyVmAsync(HttpMessageHandler handler, TimeSpan timeout, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellation.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        var work = Task.Run(() => CheckMetadataAsync(handler, token), token);
        _ = work.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            await work.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw UnverifiedVm();
        }
    }

    async Task CheckMetadataAsync(HttpMessageHandler handler, CancellationToken token)
    {
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, VmIdUri);
        request.Headers.Add("Metadata", "true");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK) throw UnverifiedVm();
        const int guidLength = 36;
        await response.Content.LoadIntoBufferAsync(guidLength, token).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        if (bytes.Length != guidLength || !Utf8Parser.TryParse(bytes, out Guid actual, out var consumed, 'D') ||
            consumed != guidLength || actual != VmId)
            throw UnverifiedVm();
    }

    static InvalidOperationException UnverifiedVm() => new("Could not verify the enrolled Azure VM identity.");
}
