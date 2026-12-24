using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Poe.Contracts;
using PoeWin;

// Production accepts session commands only. Provider enrollment is fixed to the operator’s private application directory.
if (args is not ["--session"] || !OperatingSystem.IsWindows() ||
    !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
try
{
    using var user = WindowsIdentity.GetCurrent();
    if (user.User is not { } sid || user.IsSystem || new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
        return 3;
    var owner = new Caller(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("desktop:" + sid.Value)).AsSpan(0, 16)));
    var app = DesktopState.Open();
    var directory = DesktopSession.PrivateChild(app, "Rooms");
    return await DesktopSession.RunAsync(directory, owner, new DesktopProviderEnrollment(app, sid.Value));
}
catch (Exception e) when (e is not OutOfMemoryException) { return 4; }
