using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;

namespace PoeInstall
{
    // Change one account right on one SID. No policy export, replacement, or group membership changes.
    public static class BatchLogon
    {
        const string Right = "SeBatchLogonRight";
        [StructLayout(LayoutKind.Sequential)] struct Attributes { public uint Length; public IntPtr Root, Name; public uint Flags; public IntPtr Security, Quality; }
        [StructLayout(LayoutKind.Sequential)] struct LsaString { public ushort Length, MaximumLength; public IntPtr Buffer; }
        [DllImport("advapi32.dll")] static extern uint LsaOpenPolicy(IntPtr system, ref Attributes attrs, uint mask, out IntPtr handle);
        [DllImport("advapi32.dll")] static extern uint LsaClose(IntPtr handle);
        [DllImport("advapi32.dll")] static extern uint LsaFreeMemory(IntPtr buffer);
        [DllImport("advapi32.dll")] static extern uint LsaNtStatusToWinError(uint status);
        [DllImport("advapi32.dll")] static extern uint LsaEnumerateAccountRights(IntPtr policy, byte[] sid, out IntPtr rights, out uint count);
        [DllImport("advapi32.dll")] static extern uint LsaAddAccountRights(IntPtr policy, byte[] sid, ref LsaString right, uint count);
        [DllImport("advapi32.dll")] static extern uint LsaRemoveAccountRights(IntPtr policy, byte[] sid, [MarshalAs(UnmanagedType.U1)] bool all, ref LsaString right, uint count);
        [DllImport("advapi32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
        static extern bool LogonUserW(string name, string domain, IntPtr password, int type, int provider, out IntPtr token);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

        static void Check(uint status)
        {
            if (status != 0) throw new Win32Exception((int)LsaNtStatusToWinError(status));
        }

        static IntPtr Open(uint mask)
        {
            Attributes attrs = new Attributes { Length=(uint)Marshal.SizeOf(typeof(Attributes)) };
            IntPtr policy;
            Check(LsaOpenPolicy(IntPtr.Zero,ref attrs,mask,out policy));
            return policy;
        }

        public static int Probe(string name, SecureString password)
        {
            IntPtr secret = Marshal.SecureStringToGlobalAllocUnicode(password);
            try
            {
                IntPtr token;
                if (!LogonUserW(name,".",secret,4,0,out token)) return Marshal.GetLastWin32Error();
                CloseHandle(token);
                return 0;
            }
            finally { Marshal.ZeroFreeGlobalAllocUnicode(secret); }
        }

        public static bool Has(byte[] sid, string right)
        {
            IntPtr policy = Open(0x800);
            try
            {
                IntPtr rights; uint count;
                uint status = LsaEnumerateAccountRights(policy,sid,out rights,out count);
                if (status == 0xC0000034U) return false; // STATUS_OBJECT_NAME_NOT_FOUND: no direct rights
                Check(status);
                try
                {
                    int size = Marshal.SizeOf(typeof(LsaString));
                    for (int i=0; i<count; i++)
                    {
                        var value=(LsaString)Marshal.PtrToStructure(IntPtr.Add(rights,i*size),typeof(LsaString));
                        if (right == Marshal.PtrToStringUni(value.Buffer,value.Length/2)) return true;
                    }
                    return false;
                }
                finally { LsaFreeMemory(rights); }
            }
            finally { LsaClose(policy); }
        }

        public static void Change(byte[] sid, bool grant)
        {
            IntPtr policy = Open(grant ? 0x810U : 0x800U);
            try
            {
                var right = new LsaString { Length=(ushort)(2*Right.Length), MaximumLength=(ushort)(2*(Right.Length+1)), Buffer=Marshal.StringToHGlobalUni(Right) };
                try
                {
                    uint result = grant ? LsaAddAccountRights(policy,sid,ref right,1) : LsaRemoveAccountRights(policy,sid,false,ref right,1);
                    if (!grant && result == 0xC0000034U) return;
                    Check(result);
                }
                finally { Marshal.FreeHGlobal(right.Buffer); }
            }
            finally { LsaClose(policy); }
        }
    }
}
