using System.Text.Json;

namespace Poe.Alpha.Onboarding;

/// <summary>
/// Reads the shape of <c>rooms\pilot.json</c> and reports what the Rooms host would refuse, without
/// echoing any value: certificate pins, account SIDs, executable paths and hashes never leave
/// this class. It mirrors the host's strict reading (case-sensitive members, no unknown or
/// duplicate members, 8 KiB). The host remains the authority; this only explains likely refusals.
/// HostFeatureChecks in the Rooms integration tests runs one table of files through this class and
/// through the host, and fails when the two disagree about <c>Features</c>.
/// </summary>
public static class PilotConfigReport
{
    public const int MaxBytes = 8192;
    static readonly string[] TopLevel = ["Enabled", "Port", "ServerCertificate", "OperatorCertificate", "Seats", "ConfigVersion", "Features"];
    static readonly string[] FeatureNames = ["AgentRegistry", "ProjectMemory", "Tools", "AdditionalProviders", "LiveSessions", "Engineering", "Channels", "Artifacts", "SyntheticRoom", "AlphaRoom", "SavedSessions", "Connectors", "PersonalMemory"];
    // SyntheticRoom takes any of the first; each of the second must be the only switch that is on. The host mounts no other.
    static readonly string[] WithSyntheticRoom = ["Artifacts", "Tools", "LiveSessions", "SavedSessions", "Connectors", "Engineering", "PersonalMemory"];
    static readonly string[] Alone = ["SyntheticRoom", "AlphaRoom", "ProjectMemory", "Channels"];
    // The agent and provider IDs of the Alpha profile's synthetic agents. A real seat may not use one.
    static readonly Guid[] AlphaFixtureIds = [
        new("5f187d9b-7efd-48b5-a2de-d9f6e96f71a1"), new("483ca610-4a7b-4a9a-8e6c-469b48038e31"),
        new("68a1af69-4e14-4420-833d-c63f0c3112d1"), new("477f2721-637f-4045-844d-5e48612327d9"),
        new("de651a99-648c-4e4f-ab71-a1a142dc80a9"), new("8d591814-4b0e-454a-86ef-cc4ed66489a0")];
    static readonly string[] SeatMembers = ["Family", "AgentId", "ProviderId", "ModelId", "AccountSid", "Executable", "ExecutableSha256", "ScriptSha256", "OperatorConsentUtc", "AcceptedRisks"];

    public sealed record Report(bool Valid, string Code, string Detail, bool Enabled, int? Port, int Seats,
        IReadOnlyList<string> Families, IReadOnlyList<string> EnabledFeatures, string? OperatorPin, string? ServerPin = null);

    /// <summary>OperatorPin and ServerPin are returned for the local certificate lookups only; callers must never print them.</summary>
    public static Report Read(byte[] bytes, DateTimeOffset now)
    {
        if (bytes.Length > MaxBytes) return Bad("config.size", "pilot.json is larger than 8 KiB.");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException) { return Bad("config.json", "pilot.json is not valid JSON, or repeats a member. Edit it in Notepad (as administrator) and compare with the example in the guide."); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Bad("config.json", "pilot.json must be one JSON object.");
            foreach (var p in root.EnumerateObject())
                if (!TopLevel.Contains(p.Name, StringComparer.Ordinal))
                    return Bad("config.member", "pilot.json has a member the host does not know (names are case-sensitive). Remove it.");
            if (!root.TryGetProperty("Enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Bad("config.enabled", "pilot.json needs \"Enabled\": true or false.");
            // The host reads Features before it looks at Enabled, and refuses to start over them even when it is switched off.
            bool on = enabled.ValueKind == JsonValueKind.True;
            int? port = null;
            string? server = null, op = null;
            if (on)
            {
                if (!root.TryGetProperty("Port", out var portEl) || portEl.ValueKind != JsonValueKind.Number || !portEl.TryGetInt32(out int number) || number is < 1024 or > 65535)
                    return Bad("config.port", "\"Port\" must be a whole number from 1024 to 65535 (the guide uses 8741).");
                port = number;
                (server, op) = (Pin(root, "ServerCertificate"), Pin(root, "OperatorCertificate"));
                if (server is null || op is null)
                    return Bad("config.pins", "Both certificate pins must be the full SHA-256 of the certificate: 64 hex digits.", port);
                if (string.Equals(server, op, StringComparison.OrdinalIgnoreCase))
                    return Bad("config.pins", "The server and operator certificates must be two different certificates.", port);
            }

            int version = 1;
            if (root.TryGetProperty("ConfigVersion", out var ver))
            {
                if (ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt32(out version) || version is not (1 or 2))
                    return Bad("config.version", "\"ConfigVersion\" must be 1 or 2.", port);
            }
            var features = new List<string>();
            if (root.TryGetProperty("Features", out var feat) && feat.ValueKind != JsonValueKind.Null)
            {
                if (feat.ValueKind != JsonValueKind.Object) return Bad("config.features", "\"Features\" must be an object of true/false switches.", port);
                if (version != 2) return Bad("config.features", "\"Features\" needs \"ConfigVersion\": 2.", port);
                foreach (var f in feat.EnumerateObject())
                {
                    if (!FeatureNames.Contains(f.Name, StringComparer.Ordinal)) return Bad("config.features", "\"Features\" has a switch the host does not know.", port);
                    if (f.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Bad("config.features", "Each feature switch must be true or false.", port);
                    if (f.Value.ValueKind == JsonValueKind.True) features.Add(f.Name);
                }
            }

            bool listed = root.TryGetProperty("Seats", out var list) && list.ValueKind == JsonValueKind.Array;
            var refusal = Refusal(features, listed ? [.. list.EnumerateArray()] : []);
            if (!on)
                return refusal is { } off ? Bad(off.Code, off.Detail)
                    : new(true, "config.disabled", "Rooms is switched off (\"Enabled\": false). The host prints 'Rooms pilot disabled.' and exits.", false, null, 0, [], [], null);

            var families = new List<string>();
            var ids = new HashSet<Guid>();
            if (root.TryGetProperty("Seats", out var seats) && seats.ValueKind != JsonValueKind.Null)
            {
                if (seats.ValueKind != JsonValueKind.Array) return Bad("config.seats", "\"Seats\" must be the array printed by Enable-RoomSeats.ps1.", port);
                foreach (var seat in seats.EnumerateArray())
                {
                    if (seat.ValueKind != JsonValueKind.Object) return Bad("config.seats", "Each seat must be an object as printed by Enable-RoomSeats.ps1.", port);
                    foreach (var p in seat.EnumerateObject())
                        if (!SeatMembers.Contains(p.Name, StringComparer.Ordinal)) return Bad("config.seats", "A seat has a member the host does not know. Paste the Seats fragment again.", port);
                    string family = seat.TryGetProperty("Family", out var fam) && fam.ValueKind == JsonValueKind.String ? fam.GetString()! : "";
                    if (family is not ("claude" or "codex")) return Bad("config.seats", "A seat's Family must be \"claude\" or \"codex\".", port);
                    if (families.Contains(family)) return Bad("config.seats", "The same seat family appears twice.", port);
                    families.Add(family);
                    if (!Printed(seat, family, ids))
                        return Bad("config.seats", $"The {family} seat lacks something that Enable-RoomSeats.ps1 printed, or a value in it is damaged. Paste the Seats fragment again.", port);
                    if (!seat.TryGetProperty("OperatorConsentUtc", out var consent) || consent.ValueKind != JsonValueKind.String ||
                        !Consent(consent.GetString()!, now))
                        return Bad("config.consent", $"The {family} seat needs your consent time in UTC ending in Z, not in the future (Guide: Part E, step 7).", port);
                    // The host wants every risk of the family, once each, and no other.
                    string[] risks = family == "codex" ? ["codex.apply_patch_reads"] : [];
                    if (!Listed(seat, "AcceptedRisks").SequenceEqual(risks))
                        return Bad("config.risk", risks.Length == 0 ? $"The {family} seat has no risk to accept. Remove its \"AcceptedRisks\"."
                            : $"The {family} seat needs exactly \"AcceptedRisks\": [\"{string.Join("\", \"", risks)}\"] after you have read the risk.", port);
                }
            }
            if (refusal is { } refused) return Bad(refused.Code, refused.Detail, port);
            features.Sort(StringComparer.Ordinal);
            string mode = features.SequenceEqual(["AlphaRoom"]) ? "Alpha Rooms profile: operator-created rooms with synthetic agents; needs a build that includes A01 #184" +
                    (families.Count > 0 ? ". The claude and codex seats are shown but cannot be used" : "")
                : families.Count > 0 ? $"{families.Count} live seat(s): {string.Join(", ", families)}"
                : features.Count > 0 ? "features: " + string.Join(", ", features) : "two-seat synthetic pilot";
            return new(true, "config.ok", $"Shape accepted ({mode}). Values were not printed.", true, port, families.Count, families, features, op, server);
        }
    }

    // The combinations that RoomsPilot.ValidateFeatures refuses.
    static (string Code, string Detail)? Refusal(List<string> features, JsonElement[] seats)
    {
        if (features.Contains("AlphaRoom") && features.Count > 1)
            return ("config.features", "AlphaRoom must be the only switch that is on (host: 'AlphaRoom must be enabled alone').");
        if (features.Count > 0 && !(features.Count == 1 && Alone.Contains(features[0])) &&
            !(features.Contains("SyntheticRoom") && features.All(f => f == "SyntheticRoom" || WithSyntheticRoom.Contains(f))))
            return ("config.features", $"This host accepts AlphaRoom, ProjectMemory or Channels alone, or SyntheticRoom, optionally with {string.Join(", ", WithSyntheticRoom)}.");
        if (features.Count == 0 || seats.Length == 0) return null;
        if (!features.Contains("AlphaRoom"))
            return ("config.mixed", $"Live seats cannot be combined with {features.Find(Alone.Contains)} in this host. Use one or the other.");

        static string? Text(JsonElement seat, string name) =>
            seat.ValueKind == JsonValueKind.Object && seat.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static bool Fixture(JsonElement seat, string name) => Guid.TryParse(Text(seat, name), out var id) && AlphaFixtureIds.Contains(id);
        return seats.Length == 2 && seats.Any(s => Text(s, "Family") == "claude") && seats.Any(s => Text(s, "Family") == "codex") &&
            !string.Equals(Text(seats[0], "AccountSid"), Text(seats[1], "AccountSid"), StringComparison.OrdinalIgnoreCase) &&
            !seats.Any(s => Fixture(s, "AgentId") || Fixture(s, "ProviderId")) ? null
            : ("config.mixed", "AlphaRoom accepts Seats only as one claude and one codex seat, each with its own Windows account and the IDs printed by Enable-RoomSeats.ps1. Without that pair, remove Seats.");
    }

    static string? Pin(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && CandidatePackage.IsSha256(v.GetString()) ? v.GetString() : null;

    static readonly System.Text.RegularExpressions.Regex LocalAccount = new(@"\AS-1-5-21-(?:[1-9][0-9]{0,9}-){3}[1-9][0-9]{0,9}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    static readonly System.Text.RegularExpressions.Regex LocalFile = new(@"\A[A-Za-z]:\\(?:[^\\/:*?""<>|\x00-\x1f]+\\)*[^\\/:*?""<>|\x00-\x1f]+\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // What the host requires of the printed values, as far as the file alone shows it. ActivationChecks in the seat runtime tests
    // compares this with the host. Only the enrolment record shows whether a well-formed value is the right one.
    static bool Printed(JsonElement seat, string family, HashSet<Guid> ids)
    {
        string? Text(string name) => seat.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool Id(string name) => Text(name) is not null && seat.GetProperty(name).TryGetGuid(out var id) && id != Guid.Empty && ids.Add(id);
        // A seat that starts a script has the script's hash and runs node.exe.
        bool script = seat.TryGetProperty("ScriptSha256", out var hash) && hash.ValueKind != JsonValueKind.Null;
        return Id("AgentId") && Id("ProviderId") && Text("ModelId") is { Length: <= 128 } model && !string.IsNullOrWhiteSpace(model) &&
            Text("AccountSid") is { } sid && LocalAccount.IsMatch(sid) && sid.Split('-').Skip(4).All(n => uint.TryParse(n, out _)) && uint.Parse(sid.Split('-')[^1]) >= 1000 &&
            Text("Executable") is { Length: <= 260 } file && LocalFile.IsMatch(file) && file.EndsWith(script ? @"\node.exe" : $@"\{family}.exe", StringComparison.OrdinalIgnoreCase) &&
            CandidatePackage.IsSha256(Text("ExecutableSha256")) && (!script || CandidatePackage.IsSha256(Text("ScriptSha256")));
    }

    // An absent or null list is empty, as in the host. Anything that is not a text becomes a null, which matches no risk.
    static string?[] Listed(JsonElement seat, string name) =>
        !seat.TryGetProperty(name, out var list) || list.ValueKind == JsonValueKind.Null ? []
        : list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : null)] : [null];

    // Same form as the host's check: a UTC instant ending in Z, optional fraction, nothing else.
    static readonly System.Text.RegularExpressions.Regex UtcInstant =
        new(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?Z\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    static bool Consent(string value, DateTimeOffset now) =>
        UtcInstant.IsMatch(value) &&
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var t) && t <= now;

    static Report Bad(string code, string detail, int? port = null) => new(false, code, detail, true, port, 0, [], [], null);
}
