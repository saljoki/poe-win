using System.Security.AccessControl;
using System.Security.Principal;

internal static class FixtureDirectory
{
    public static DirectoryInfo Create()
    {
        var directory=new DirectoryInfo(Path.Combine(Path.GetTempPath(),"poe-store-fixture-"+Guid.NewGuid().ToString("N")));
        if (OperatingSystem.IsWindows())
        {
            using var identity=WindowsIdentity.GetCurrent();
            var acl=new DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected:true,preserveInheritance:false);
            acl.AddAccessRule(new FileSystemAccessRule(identity.User!,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            directory.Create(acl);
        }
        else Directory.CreateDirectory(directory.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        return directory;
    }

    // Deliberately weaken an empty negative-test directory, never the data directory.
    public static void GrantOtherRead(DirectoryInfo directory)
    {
        if (OperatingSystem.IsWindows())
        {
            var acl=directory.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid,null),
                FileSystemRights.Read,AccessControlType.Allow));
            directory.SetAccessControl(acl);
        }
        else File.SetUnixFileMode(directory.FullName,File.GetUnixFileMode(directory.FullName)|UnixFileMode.GroupExecute);
    }
}
