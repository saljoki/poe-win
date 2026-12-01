using System.Security.Cryptography;
using System.Text.RegularExpressions;

try
{
    if (args.Length != 0 || !Regex.IsMatch("poe-123", @"\Apoe-[0-9]{3}\z")) return 1;
    Span<byte> destination = stackalloc byte[24];
    RandomNumberGenerator.Fill(destination);
    return 0;
}
catch (Exception e) { return 0x27000000 | (e.HResult & 0xffff); }
