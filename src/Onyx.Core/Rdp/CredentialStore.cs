using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Onyx.Core.Rdp;

/// <summary>
/// Минимальная обёртка над Windows Credential Manager (CredWrite/CredRead/CredDelete).
/// Пароль передаётся в API напрямую, без командной строки.
/// </summary>
public static class CredentialStore
{
    private const int CRED_TYPE_GENERIC = 1;
    private const int CRED_PERSIST_SESSION = 1;
    private const int ERROR_NOT_FOUND = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref CREDENTIAL credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    /// <summary>Снимок существующей учётной записи, чтобы вернуть её на место.</summary>
    public sealed class Snapshot
    {
        internal string Target = "";
        internal string UserName = "";
        internal string? Comment;
        internal int Persist;
        internal byte[] Blob = [];

        public void Wipe() => Array.Clear(Blob);
    }

    public static void Write(string target, string userName, ReadOnlySpan<char> password, string comment)
    {
        var blob = new byte[Encoding.Unicode.GetByteCount(password)];
        Encoding.Unicode.GetBytes(password, blob);
        try { WriteRaw(target, userName, blob, comment, CRED_PERSIST_SESSION); }
        finally { Array.Clear(blob); }
    }

    public static Snapshot? Read(string target)
    {
        if (!CredRead(target, CRED_TYPE_GENERIC, 0, out var ptr))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ERROR_NOT_FOUND) return null;
            throw new Win32Exception(err);
        }
        try
        {
            var c = Marshal.PtrToStructure<CREDENTIAL>(ptr);
            var blob = new byte[c.CredentialBlobSize];
            if (c.CredentialBlobSize > 0) Marshal.Copy(c.CredentialBlob, blob, 0, blob.Length);
            return new Snapshot { Target = target, UserName = c.UserName ?? "", Comment = c.Comment, Persist = c.Persist, Blob = blob };
        }
        finally { CredFree(ptr); }
    }

    public static string? ReadComment(string target)
    {
        var s = Read(target);
        s?.Wipe();
        return s?.Comment;
    }

    public static void Restore(Snapshot s)
    {
        try { WriteRaw(s.Target, s.UserName, s.Blob, s.Comment, s.Persist); }
        finally { s.Wipe(); }
    }

    public static bool Delete(string target)
    {
        if (CredDelete(target, CRED_TYPE_GENERIC, 0)) return true;
        int err = Marshal.GetLastWin32Error();
        if (err == ERROR_NOT_FOUND) return false;
        throw new Win32Exception(err);
    }

    private static void WriteRaw(string target, string userName, byte[] blob, string? comment, int persist)
    {
        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = target,
                UserName = userName,
                Comment = comment,
                CredentialBlob = handle.AddrOfPinnedObject(),
                CredentialBlobSize = blob.Length,
                Persist = persist,
            };
            if (!CredWrite(ref cred, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { handle.Free(); }
    }
}
