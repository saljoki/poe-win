using PoeWin;

internal static class WorkerProfileChecks
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void NativeLifecycle()
    {
        string installed=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PoeWin","state");
        string sid=File.ReadAllText(Path.Combine(installed,"worker.sid"));
        string secret=WorkerPassword.Read(Console.OpenStandardInput());
        // A second, unique receipt creates a distinct package for this test.
        // Do not modify the pilot's registered package or active receipt.
        string state=Directory.CreateDirectory(Path.Combine(installed,"profile-drill-"+Guid.NewGuid().ToString("N"))).FullName;
        string receipt=Path.Combine(state,"worker-package.json");
        string retained,workspace;
        WorkerRegistration registration;
        using (var owner=WorkerProfile.Logon(secret,sid))
        {
            registration=owner.Provision(state);
            if (owner.Provision(state)!=registration || registration.RegistryPhase!="fresh") throw new Exception("Installer rerun replaced the package identity");
            using (var checkedWorkspace=owner.OpenWorkspace(state,out string packageSid))
            {
                workspace=checkedWorkspace.Path;
                if (packageSid!=registration.PackageSid) throw new Exception("Unexpected package SID from active workspace");
                File.WriteAllText(Path.Combine(workspace,"poe-owned-evidence.txt"),"drill evidence");
            }
            // Simulate a lost uninstall while the new registration is sealed.
            // Direct retirement must refuse before moving the directory or
            // disturbing the OS mapping. This fixture never edited a real DACL.
            var sealedRecord = registration with {RegistryPhase="sealed",RegistryTree=new string('A',64)};
            RunStore.Atomic(receipt,System.Text.Json.JsonSerializer.Serialize(sealedRecord));
            if(!owner.BeginRegistryRetirement(state) || !owner.BeginRegistryRetirement(state))
                throw new Exception("Registry restoration phase was not replayable");
            try { using var running=owner.OpenWorkspace(state,out _);throw new Exception("Resumed a retiring worker"); }
            catch(InvalidOperationException) {}
            try { owner.Retire(state);throw new Exception("Unregistered a sealed profile"); }
            catch(InvalidOperationException) {}
            if (!Directory.Exists(workspace) || !File.Exists(receipt))
                throw new Exception("Early retirement moved the package or its ownership record");
            RunStore.Atomic(receipt,System.Text.Json.JsonSerializer.Serialize(registration));
            owner.Retire(state);
            retained=Path.Combine(state,"retained-"+registration.PackageName,"AC","poe-owned-evidence.txt");
            if (File.Exists(receipt) || Directory.Exists(workspace) || File.ReadAllText(retained)!="drill evidence")
                throw new Exception("Retirement lost the evidence or left the active workspace");
            // Reconstitute the precise durable state after deregistration but
            // before receipt deletion, then release/reacquire the user's hive.
            RunStore.Atomic(receipt,System.Text.Json.JsonSerializer.Serialize(registration with {Phase="retaining"}));
        }
        using (var retry=WorkerProfile.Logon(secret,sid)) retry.Retire(state);
        if(File.Exists(receipt) || File.ReadAllText(retained)!="drill evidence")
            throw new Exception("Interrupted worker retirement could not be replayed");
        // Leave the short private archive for operator inspection. Do not walk
        // arbitrary profile-generated junctions as an administrator on cleanup.
        Console.WriteLine("PASS worker package rerun, retained archive and replay after OS deregistration");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void RegistrySecurityChecks(Action<bool,string> check)
    {
        var worker=new System.Security.Principal.SecurityIdentifier("S-1-5-21-111-222-333-1001");
        var package=new System.Security.Principal.SecurityIdentifier("S-1-15-2-12345");
        var descriptor=new System.Security.AccessControl.RawSecurityDescriptor($"O:{worker.Value}D:(A;;KA;;;SY)(A;;KR;;;{package.Value})");
        try {WorkerPrivateRegistry.SetDenials(descriptor,worker,package,worker,false);throw new Exception("Accepted writable registry");}
        catch (InvalidDataException) {}
        bool added=WorkerPrivateRegistry.SetDenials(descriptor,worker,package,worker,true);
        byte[] bytes=new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes,0);
        var observed=new System.Security.AccessControl.RawSecurityDescriptor(bytes,0);
        check(added && observed.DiscretionaryAcl?.Count==5 &&
            !WorkerPrivateRegistry.SetDenials(observed,worker,package,worker,true) &&
            !WorkerPrivateRegistry.SetDenials(observed,worker,package,worker,false),
            "package registry sealing preserves existing rights, denies three mutating principals and replays idempotently");
        observed.DiscretionaryAcl!.RemoveAce(0);
        try {WorkerPrivateRegistry.SetDenials(observed,worker,package,worker,false);throw new Exception("Accepted registry ACL drift");}
        catch (InvalidDataException) {}
        check(true,"sealed registry refuses missing owner protection on a subsequent launch");
    }

    internal static void Run(string directory,Action<bool,string> check)
    {
        WorkerEnvironmentChecks.Run(check);
        const string testValue="synthetic+fixture/1";
        var ascii=System.Text.Encoding.ASCII.GetBytes(testValue+"\r\n");
        byte[] preamble=[0xef,0xbb,0xbf];
        using(var plain=new MemoryStream(ascii))
        using(var bom=new MemoryStream([..preamble,..ascii]))
            check(WorkerPassword.Read(plain)==testValue && WorkerPassword.Read(bom)==testValue,
                "worker credential input preserves generated ASCII with or without a PowerShell UTF-8 preamble");
        const string sid="S-1-5-21-111-222-333-1001";
        var installation=Guid.NewGuid();
        var name=WorkerRegistration.NameFor(sid,installation);
        check(name==WorkerRegistration.NameFor(sid,installation) && name!=WorkerRegistration.NameFor(sid+"0",installation) &&
            name!=WorkerRegistration.NameFor(sid,Guid.NewGuid()) && name.Length<=64,
            "package registration is stable for one installation and distinct across workers and reinstalls");
        try {WorkerRegistration.NameFor("S-1-5-18",installation);throw new Exception("Unexpected package for SYSTEM");}
        catch(InvalidDataException) {}
        var fresh=new WorkerRegistration(sid,installation,name,"package",new string('0',48),"active","fresh");
        string digest=new string('A',64);
        check(fresh.ValidRegistryPhase() && (fresh with {RegistryPhase=null}).ValidRegistryPhase() &&
            (fresh with {RegistryPhase="sealing",RegistryTree=digest}).ValidRegistryPhase() &&
            (fresh with {RegistryPhase="sealed",RegistryTree=digest,Phase="restoring"}).ValidRegistryPhase() &&
            (fresh with {RegistryPhase="restored",RegistryTree=digest,Phase="retaining"}).ValidRegistryPhase(),
            "new, retiring and legacy enrollment receipts retain their distinct registry provenance");
        check(!(fresh with {RegistryTree=digest}).ValidRegistryPhase() &&
            !(fresh with {RegistryPhase="sealed"}).ValidRegistryPhase() &&
            !(fresh with {RegistryPhase="sealed",RegistryTree=digest,Phase="registering"}).ValidRegistryPhase() &&
            !(fresh with {RegistryPhase="sealed",RegistryTree=digest,Phase="retaining"}).ValidRegistryPhase() &&
            !(fresh with {RegistryPhase="restored",RegistryTree=digest,Phase="active"}).ValidRegistryPhase() &&
            !(fresh with {RegistryPhase="pending"}).ValidRegistryPhase(),
            "incomplete or inconsistent registry seal receipts refuse");
        if (!OperatingSystem.IsWindows()) return;
        RegistrySecurityChecks(check);

        string parent=Directory.CreateDirectory(Path.Combine(directory,"package-retention")).FullName;
        string original=Directory.CreateDirectory(Path.Combine(parent,"store")).FullName;
        string work=Directory.CreateDirectory(Path.Combine(original,"LocalState")).FullName;
        string archive=Path.Combine(parent,"retained");
        File.WriteAllText(Path.Combine(work,"run.txt"),"retained output");
        string id;
        using(var store=WorkerDirectory.Open(original))
        {
            id=store.Id;
            using var active=WorkerDirectory.Open(work, expectedParentId:id);
            try { using var mismatch=WorkerDirectory.Open(work, expectedParentId:new string('0',48));throw new Exception("Accepted store replacement");}
            catch(IOException) {}
        }
        using(var selected=WorkerDirectory.Open(original,forRename:true)) selected.Rename(archive);
        using(var retained=WorkerDirectory.Open(archive))
            check(retained.Id==id && !Directory.Exists(original) && File.ReadAllText(Path.Combine(archive,"LocalState","run.txt"))=="retained output",
                "worker package retention moves the same directory and preserves its payload");
        Directory.CreateDirectory(original);
        File.WriteAllText(Path.Combine(original,"untouched"),"source retained on conflict");
        using(var selected=WorkerDirectory.Open(original,forRename:true))
        {
            try { selected.Rename(archive);throw new Exception("Replaced an existing archive"); }
            catch(System.ComponentModel.Win32Exception) {}
        }
        check(File.Exists(Path.Combine(original,"untouched")) && File.Exists(Path.Combine(archive,"LocalState","run.txt")),
            "archive conflict leaves both source and original retained store intact");
        string link=Path.Combine(parent,"linked-store");
        try {Directory.CreateSymbolicLink(link,archive);}
        catch(UnauthorizedAccessException) {Console.WriteLine("SKIP package directory symlink test requires Windows symlink privileges");return;}
        try { using var linked=WorkerDirectory.Open(Path.Combine(link,"LocalState"));throw new Exception("Followed a linked package ancestor");}
        catch(IOException) {}
        check(File.Exists(Path.Combine(archive,"LocalState","run.txt")),"a linked worker package ancestor is refused before touching its target");
    }
}
