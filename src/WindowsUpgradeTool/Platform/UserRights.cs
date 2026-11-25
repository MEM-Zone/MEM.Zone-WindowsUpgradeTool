using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>User Rights Assignment in the local security policy, through LSA.</summary>
    internal static class UserRights
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct LsaUnicodeString
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LsaObjectAttributes
        {
            public int Length;
            public IntPtr RootDirectory;
            public IntPtr ObjectName;
            public uint Attributes;
            public IntPtr SecurityDescriptor;
            public IntPtr SecurityQualityOfService;
        }

        [DllImport("advapi32.dll")]
        private static extern uint LsaOpenPolicy(IntPtr systemName, ref LsaObjectAttributes attributes, uint access, out IntPtr policy);

        [DllImport("advapi32.dll")]
        private static extern uint LsaAddAccountRights(IntPtr policy, byte[] accountSid, LsaUnicodeString[] rights, uint count);

        [DllImport("advapi32.dll")]
        private static extern uint LsaClose(IntPtr policy);

        [DllImport("advapi32.dll")]
        private static extern int LsaNtStatusToWinError(uint status);

        private const uint PolicyCreateAccount = 0x10, PolicyLookupNames = 0x800;

        /// <summary>
        /// Adds <paramref name="rights"/> to <paramref name="account"/>; the rights' other holders keep them. A token gets them
        /// at its next sign-in, and a domain policy that assigns them replaces the list at its next refresh.
        /// </summary>
        public static void Grant(SecurityIdentifier account, IList<string> rights)
        {
            var attributes = new LsaObjectAttributes { Length = Marshal.SizeOf(typeof(LsaObjectAttributes)) };
            var status = LsaOpenPolicy(IntPtr.Zero, ref attributes, PolicyCreateAccount | PolicyLookupNames, out var policy);
            if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
            var names = rights.Select(r => new LsaUnicodeString
            {
                Buffer = Marshal.StringToHGlobalUni(r),
                Length = (ushort)(r.Length * 2),
                MaximumLength = (ushort)(r.Length * 2 + 2),
            }).ToArray();
            try
            {
                var sid = new byte[account.BinaryLength];
                account.GetBinaryForm(sid, 0);
                status = LsaAddAccountRights(policy, sid, names, (uint)names.Length);
                if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
            }
            finally
            {
                foreach (var name in names) Marshal.FreeHGlobal(name.Buffer);
                LsaClose(policy);
            }
        }
    }
}
