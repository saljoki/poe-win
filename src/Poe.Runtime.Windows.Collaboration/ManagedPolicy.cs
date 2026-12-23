using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

internal enum ManagedSourceState { Absent, Present, Unreadable }
internal enum ManagedSourceRoot { ProgramFiles, ProgramData, MachineRegistry64, MachineRegistry32, UserRegistry,
    // Decision 18. UserProfile is the seat's own profile. ProgramDataGuard is a folder whose access
    // rules are checked: Absent means the rule in ProgramDataAccess.Safe holds, Present that it does not.
    UserProfile, ProgramDataGuard }

// One administrator-managed configuration source that the pinned client reads and that the
// fixed command line cannot switch off. Reason is internal: it never reaches a TurnResult.
internal sealed record ManagedPolicySource(string Reason,NativeFamily Family,ManagedSourceRoot Root,string Path)
{
    internal bool IsRegistry => Root is ManagedSourceRoot.MachineRegistry64 or ManagedSourceRoot.MachineRegistry32 or ManagedSourceRoot.UserRegistry;
}

internal sealed record ManagedPolicyFinding(ManagedPolicySource Source,ManagedSourceState State);

// Observes one source. Any entry at the path, whatever its type, is Present. A source that
// cannot be inspected for a reason other than not existing is Unreadable.
internal interface IManagedPolicyProbe
{
    ManagedSourceState Observe(ManagedPolicySource source);
}

// Revision 1, decision 6a: the seat worker refuses a turn while any managed source exists.
internal static class ManagedPolicy
{
    internal const string Diagnostic = "runtime.client_policy_unverified";

    // Sources and their citations are listed in docs/collaboration/providers.md.
    internal static readonly ImmutableArray<ManagedPolicySource> Sources = [
        new("claude.managed_settings_file",NativeFamily.Claude,ManagedSourceRoot.ProgramFiles,@"ClaudeCode\managed-settings.json"),
        new("claude.managed_settings_directory",NativeFamily.Claude,ManagedSourceRoot.ProgramFiles,@"ClaudeCode\managed-settings.d"),
        new("claude.managed_mcp_file",NativeFamily.Claude,ManagedSourceRoot.ProgramFiles,@"ClaudeCode\managed-mcp.json"),
        new("claude.machine_policy_key_64",NativeFamily.Claude,ManagedSourceRoot.MachineRegistry64,@"SOFTWARE\Policies\ClaudeCode"),
        new("claude.machine_policy_key_32",NativeFamily.Claude,ManagedSourceRoot.MachineRegistry32,@"SOFTWARE\Policies\ClaudeCode"),
        new("claude.user_policy_key",NativeFamily.Claude,ManagedSourceRoot.UserRegistry,@"SOFTWARE\Policies\ClaudeCode"),
        // The Codex system layer folder holds config.toml, requirements.toml and hooks.json.
        new("codex.system_config_directory",NativeFamily.Codex,ManagedSourceRoot.ProgramData,@"OpenAI\Codex"),
        new("codex.machine_policy_key_64",NativeFamily.Codex,ManagedSourceRoot.MachineRegistry64,@"SOFTWARE\Policies\OpenAI\Codex"),
        new("codex.machine_policy_key_32",NativeFamily.Codex,ManagedSourceRoot.MachineRegistry32,@"SOFTWARE\Policies\OpenAI\Codex"),
    ];

    // Decision 18 adds two Codex conditions to the same rule and diagnostic. The parent guard comes
    // first: the absence of OpenAI\Codex means something only while nobody else can create it.
    internal static readonly ImmutableArray<ManagedPolicySource> SeatSources = [
        new("codex.system_config_parent",NativeFamily.Codex,ManagedSourceRoot.ProgramDataGuard,"OpenAI"),
        ..Sources,
        new("codex.home_env_file",NativeFamily.Codex,ManagedSourceRoot.UserProfile,@".codex\.env"),
    ];

    // #190: an attended Codex turn runs on the operator's own profile, where an isolated seat's is empty. The client keeps an
    // organisation's cloud policy there, and adds the global instruction files to the prompt whatever the command line says.
    internal static readonly ImmutableArray<ManagedPolicySource> AttendedSources = [
        ..SeatSources,
        new("codex.home_cloud_policy",NativeFamily.Codex,ManagedSourceRoot.UserProfile,@".codex\cloud-config-bundle-cache.json"),
        new("codex.home_instructions",NativeFamily.Codex,ManagedSourceRoot.UserProfile,@".codex\AGENTS.md"),
        new("codex.home_instructions_override",NativeFamily.Codex,ManagedSourceRoot.UserProfile,@".codex\AGENTS.override.md"),
    ];

    internal static ManagedPolicyFinding? InspectAttended(NativeFamily family,IManagedPolicyProbe probe) => Inspect(family,probe,AttendedSources);

    // Returns the first source that is not proven absent, or null when every source of the family is absent.
    internal static ManagedPolicyFinding? Inspect(NativeFamily family,IManagedPolicyProbe probe) => Inspect(family,probe,Sources);

    internal static ManagedPolicyFinding? Inspect(NativeFamily family,IManagedPolicyProbe probe,ImmutableArray<ManagedPolicySource> sources)
    {
        ArgumentNullException.ThrowIfNull(probe);
        foreach(var source in sources)
        {
            if(source.Family!=family)continue;
            ManagedSourceState state;
            try{state=probe.Observe(source);}
            catch(Exception){state=ManagedSourceState.Unreadable;}
            if(state!=ManagedSourceState.Absent)return new(source,state);
        }
        return null;
    }

    // Runs after the executable pin check. start creates the scratch and the client process;
    // it is called only when no managed source exists.
    internal static Task<TurnResult> GuardAsync(NativeFamily family,IManagedPolicyProbe probe,
        Action<ManagedPolicyFinding>? refused,Func<Task<TurnResult>> start) => GuardAsync(family,probe,refused,start,Sources);

    internal static async Task<TurnResult> GuardAsync(NativeFamily family,IManagedPolicyProbe probe,
        Action<ManagedPolicyFinding>? refused,Func<Task<TurnResult>> start,ImmutableArray<ManagedPolicySource> sources)
    {
        var finding=Inspect(family,probe,sources);
        if(finding!=null)
        {
            refused?.Invoke(finding);
            return WindowsTurnLauncher.Stop(TurnStatus.Denied,Diagnostic);
        }
        return await start();
    }
}
