using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// フォルダーのアクセス権の行を、1行ずつ足す・外す（仕事の範囲。WorkRangeFixer から使う）。
/// .NET のアクセス権の部品は、同じ相手の行を1つにまとめてしまい、外すときに元の行まで変わるため、
/// Windows の形のまま扱う。足すのも外すのも「まったく同じ行」だけで、ほかの行には触れない。
/// </summary>
internal static class FolderAcl
{
    public const string OwnerRightsSid = "S-1-3-4";

    // CreateFiles・CreateDirectories・WriteExtendedAttributes・WriteAttributes・Delete・DeleteSubdirectoriesAndFiles・ChangePermissions・TakeOwnership
    public const int ReadOnlyDeny = 0x2 | 0x4 | 0x10 | 0x100 | 0x10000 | 0x40 | 0x40000 | 0x80000;
    // 上に加えて ReadData・ReadExtendedAttributes・ExecuteFile（ReadAttributes と ReadPermissions は照合で読むため残す）
    public const int ForbidDeny = ReadOnlyDeny | 0x1 | 0x8 | 0x20;
    public const int ListOnly = 0x1;
    public const int ReadPermissions = 0x20000;
    public const int ChangePermissions = 0x40000;
    public const int Modify = 0x301BF;
    public const int WriteFiles = 0x2;
    private const int Synchronize = 0x100000;

    /// <summary>1行。Inherit＝中のものへ受け継ぐ。</summary>
    public sealed record Line(bool Deny, string Sid, int Mask, bool Inherit)
    {
        public bool Matches(GenericAce ace, bool inherited = false) =>
            ace is CommonAce a && !a.IsCallback &&
            a.AceQualifier == (Deny ? AceQualifier.AccessDenied : AceQualifier.AccessAllowed) &&
            a.AccessMask == Mask && a.SecurityIdentifier.Value == Sid &&
            ((a.AceFlags & AceFlags.Inherited) != 0) == inherited &&
            (inherited || (a.AceFlags & ~AceFlags.Inherited) == (Inherit ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.None));

        public CommonAce ToAce() => new(
            Inherit ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.None,
            Deny ? AceQualifier.AccessDenied : AceQualifier.AccessAllowed, Mask, new SecurityIdentifier(Sid), false, null);
    }

    public static RawSecurityDescriptor Read(string path)
    {
        int rc = GetNamedSecurityInfo(path, SeFileObject, 0x7 /* 持ち主・グループ・アクセス権 */, out _, out _, out _, out _, out IntPtr sd);
        if (rc != 0)
            throw new Win32Exception(rc);
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(sd)];
            Marshal.Copy(sd, bytes, 0, bytes.Length);
            return new RawSecurityDescriptor(bytes, 0);
        }
        finally
        {
            LocalFree(sd);
        }
    }

    public static bool HasAll(string path, IEnumerable<Line> lines)
    {
        var acl = Read(path).DiscretionaryAcl;
        return acl != null && lines.All(l => acl.Cast<GenericAce>().Any(a => l.Matches(a)));
    }

    /// <summary>
    /// 行を外してから足す。propagate＝中のものへ受け継がせる。false のときは、そのフォルダー自身だけを書き、
    /// 中のもののアクセス権には決して触れない（別の Windows のドライブの入口）。戻り値は、外そうとして見つからなかった行の数。
    /// </summary>
    public static int Change(string path, IEnumerable<Line> remove, IEnumerable<Line> add, bool propagate)
    {
        var sd = Read(path);
        var acl = sd.DiscretionaryAcl ?? throw new InvalidOperationException("アクセス権の決まりがない場所のため、変えられません。");
        int missing = 0;
        foreach (var line in remove)
        {
            int at = -1;
            for (int i = 0; i < acl.Count && at < 0; i++)
                if (line.Matches(acl[i])) at = i;
            if (at < 0) missing++;
            else acl.RemoveAce(at);
        }
        foreach (var line in add)
        {
            int at = 0;
            // 決まった並び：直接の拒否 → 直接の許可 → 受け継いだもの
            if (!line.Deny)
                while (at < acl.Count && acl[at] is CommonAce { AceQualifier: AceQualifier.AccessDenied } d && !d.IsInherited)
                    at++;
            acl.InsertAce(at, line.ToAce());
        }

        if (!propagate)
        {
            WriteOnlyHere(path, sd);
            return missing;
        }
        var bytes = new byte[acl.BinaryLength];
        acl.GetBinaryForm(bytes, 0);
        bool isProtected = (sd.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0;
        uint info = 0x4u | (isProtected ? 0x80000000u : 0x20000000u);
        int rc = SetNamedSecurityInfo(path, SeFileObject, info, IntPtr.Zero, IntPtr.Zero, bytes, IntPtr.Zero);
        if (rc != 0)
            throw new Win32Exception(rc);
        return missing;
    }

    private static void WriteOnlyHere(string path, RawSecurityDescriptor sd)
    {
        if ((sd.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0)
            sd.SetFlags(sd.ControlFlags | ControlFlags.DiscretionaryAclAutoInheritRequired);
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        using var handle = Open(path, 0x20000 | 0x40000);
        if (!SetKernelObjectSecurity(handle, 0x4, bytes))
            throw new Win32Exception();
    }

    /// <summary>
    /// そのアカウントが、そこでもともとできること（変更の範囲まで）。DesktopCTL が書いた行は除いて数える。
    /// 例外の許可は、この範囲だけにする（権限を増やさないため）。調べられなければ null。
    /// </summary>
    public static int? OriginalRights(string path, string sid)
    {
        try
        {
            var sd = Read(path);
            var acl = sd.DiscretionaryAcl;
            if (acl == null)
                return null;
            for (int i = acl.Count - 1; i >= 0; i--)
                if (IsOurs(acl[i], sid)) acl.RemoveAce(i);
            var sdBytes = new byte[sd.BinaryLength];
            sd.GetBinaryForm(sdBytes, 0);
            var id = new SecurityIdentifier(sid);
            var sidBytes = new byte[id.BinaryLength];
            id.GetBinaryForm(sidBytes, 0);

            if (!AuthzInitializeResourceManager(1 /* 監査なし */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, null, out IntPtr manager))
                throw new Win32Exception();
            IntPtr context = IntPtr.Zero, granted = IntPtr.Zero;
            try
            {
                if (!AuthzInitializeContextFromSid(0, sidBytes, manager, IntPtr.Zero, 0, IntPtr.Zero, out context))
                    throw new Win32Exception();
                granted = Marshal.AllocHGlobal(12);
                var request = new AuthzRequest { DesiredAccess = 0x02000000 /* できることすべて */ };
                var reply = new AuthzReply { Length = 1, Granted = granted, Sacl = granted + 4, Error = granted + 8 };
                if (!AuthzAccessCheck(0, context, ref request, IntPtr.Zero, sdBytes, IntPtr.Zero, 0, ref reply, IntPtr.Zero))
                    throw new Win32Exception();
                int mask = Marshal.ReadInt32(granted) & Modify;
                return mask == 0 ? 0 : mask | Synchronize;
            }
            finally
            {
                if (granted != IntPtr.Zero) Marshal.FreeHGlobal(granted);
                if (context != IntPtr.Zero) AuthzFreeContext(context);
                AuthzFreeResourceManager(manager);
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"FolderAcl: もともとの権限を調べられない path={path} error={ex.Message}");
            return null;
        }
    }

    /// <summary>DesktopCTL の守りの行と同じ形か（受け継いだものも含む）。</summary>
    private static bool IsOurs(GenericAce ace, string sid) =>
        ace is CommonAce a &&
        ((a.AceQualifier == AceQualifier.AccessDenied && a.SecurityIdentifier.Value == sid &&
          a.AccessMask is ReadOnlyDeny or ForbidDeny or ListOnly) ||
         (a.AceQualifier == AceQualifier.AccessAllowed && a.SecurityIdentifier.Value == OwnerRightsSid &&
          a.AccessMask is ReadPermissions or (ReadPermissions | ChangePermissions)));

    // ===== 名前が変わっても見つけるための番号 =====

    /// <summary>そのフォルダーがあるドライブの番号と、フォルダーの番号。</summary>
    public static (string Volume, long Id) Identify(string path)
    {
        var volume = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPoint(Path.GetPathRoot(path)!, volume, volume.Capacity))
            throw new Win32Exception();
        using var handle = Open(path, 0x80 /* 属性を読む */);
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception();
        return (volume.ToString(), ((long)info.IndexHigh << 32) | info.IndexLow);
    }

    /// <summary>番号から今の場所を求める。Connected＝そのドライブがつながっているか。Path が null なら、フォルダーはもうない。</summary>
    public static (bool Connected, string? Path) Find(string volume, long id)
    {
        Microsoft.Win32.SafeHandles.SafeFileHandle hint;
        try { hint = Open(volume, 0x80); }
        catch (Win32Exception) { return (false, null); }
        using (hint)
        {
            var descriptor = new FileIdDescriptor { Size = Marshal.SizeOf<FileIdDescriptor>(), Type = 0, Id = id };
            using var handle = OpenFileById(hint, ref descriptor, 0x80, 7, IntPtr.Zero, 0x02000000);
            return (true, handle.IsInvalid ? null : FinalPath(handle));
        }
    }

    /// <summary>つなぎ（リンク・割り当てたドライブ）をたどった、本当の場所。読めなければ null。</summary>
    public static string? FinalPath(string path)
    {
        try
        {
            using var handle = Open(path, 0x80);
            return FinalPath(handle);
        }
        catch (Win32Exception) { return null; }
    }

    private static string? FinalPath(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var text = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandle(handle, text, (uint)text.Capacity, 0);
        if (length == 0 || length >= text.Capacity)
            return null;
        string path = text.ToString();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static Microsoft.Win32.SafeHandles.SafeFileHandle Open(string path, uint access)
    {
        var handle = CreateFile(path, access, 7, IntPtr.Zero, 3, 0x02000000 /* フォルダーを開く */, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error);
    }

    private const int SeFileObject = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct FileIdDescriptor
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(4)] public int Type;
        [FieldOffset(8)] public long Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AuthzRequest
    {
        public int DesiredAccess;
        public IntPtr PrincipalSelfSid, ObjectTypeList;
        public int ObjectTypeListLength;
        public IntPtr OptionalArguments;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AuthzReply
    {
        public int Length;
        public IntPtr Granted, Sacl, Error;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetNamedSecurityInfoW")]
    private static extern int GetNamedSecurityInfo(string name, int type, uint info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr sd);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "SetNamedSecurityInfoW")]
    private static extern int SetNamedSecurityInfo(string name, int type, uint info, IntPtr owner, IntPtr group, byte[] dacl, IntPtr sacl);
    [DllImport("advapi32.dll")]
    private static extern int GetSecurityDescriptorLength(IntPtr sd);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetKernelObjectSecurity(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint info, byte[] sd);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenFileById(Microsoft.Win32.SafeHandles.SafeFileHandle hint, ref FileIdDescriptor id, uint access, uint share, IntPtr security, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
    private static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeNameForVolumeMountPointW")]
    private static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder name, int length);
    [DllImport("authz.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool AuthzInitializeResourceManager(int flags, IntPtr callback, IntPtr groups, IntPtr free, string? name, out IntPtr manager);
    [DllImport("authz.dll", SetLastError = true)]
    private static extern bool AuthzInitializeContextFromSid(int flags, byte[] sid, IntPtr manager, IntPtr expires, long id, IntPtr args, out IntPtr context);
    [DllImport("authz.dll", SetLastError = true)]
    private static extern bool AuthzAccessCheck(int flags, IntPtr context, ref AuthzRequest request, IntPtr audit, byte[] sd, IntPtr more, int moreCount, ref AuthzReply reply, IntPtr cache);
    [DllImport("authz.dll")]
    private static extern bool AuthzFreeContext(IntPtr context);
    [DllImport("authz.dll")]
    private static extern bool AuthzFreeResourceManager(IntPtr manager);
}
