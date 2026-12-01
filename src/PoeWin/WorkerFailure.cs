using System.Text;

namespace PoeWin;

internal static class WorkerFailure
{
    // The trusted fixture records only managed type and method names and numeric
    // errors. Do not copy exception messages, arguments or worker output into state.
    static bool Symbol(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '_' or ':' or ' ' or '-';
    internal static int Record(Exception error, string[] args)
    {
        try
        {
            if (args is ["fixture", var id, _] && id.Length is > 0 and < 80 &&
                id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                var parts = new List<string>();
                for (Exception? ex=error; ex != null && parts.Count < 5; ex=ex.InnerException)
                {
                    var type = ex is TypeInitializationException init ? init.TypeName : ex.GetType().FullName;
                    string item = $"{type} {ex.TargetSite?.DeclaringType?.Name}.{ex.TargetSite?.Name} {ex.HResult:X8}";
                    parts.Add(new string(item.Where(Symbol).Take(140).ToArray()));
                }
                using var f=new FileStream(Path.Combine(Environment.CurrentDirectory,id+".boot"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
                f.Write(Encoding.ASCII.GetBytes(string.Join(" - ",parts)));
            }
        }
        catch { } // Diagnostic failures must preserve the original return code.
        return 0x47000000 | (error.GetBaseException().HResult & 0xffff);
    }

    internal static string? Read(string workspace, string id)
    {
        try
        {
            using var f=OperatorFile.OpenRead(Path.Combine(workspace,id+".boot"));
            if (f.Length is < 1 or > 720) return null;
            var buffer=new byte[(int)f.Length];
            f.ReadExactly(buffer);
            return buffer.All(b => b < 128 && Symbol((char)b)) ? Encoding.ASCII.GetString(buffer) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
