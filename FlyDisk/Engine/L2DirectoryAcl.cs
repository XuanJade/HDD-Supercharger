// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
// This file is part of FlyDisk (GPL-3.0-or-later).
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace FlyDisk.Engine
{
    /// <summary>
    /// FD-034：L2 缓存目录是安全资产（cache.dat、账本和 wb.journal 可被伪造）。
    /// 只允许本机 Administrators 与 SYSTEM 完全控制，并关闭继承，避免卷上普通用户可写。
    /// 非 NTFS 或设置失败时 fail-closed，由调用方拒绝使用该目录。
    /// </summary>
    internal static class L2DirectoryAcl
    {
        /// <summary>仅测试进程设置：非提权测试令牌需要保留当前用户以清理/读取夹具。生产默认 null，只写 Admin+SYSTEM。</summary>
        internal static SecurityIdentifier? TestAdditionalAllowedSid { get; set; }

        internal static bool TryRestrictToAdminAndSystem(string directory, out string error)
        {
            error = string.Empty;
            try
            {
                string root = Path.GetPathRoot(directory) ?? string.Empty;
                if (root.Length == 0 || !string.Equals(new DriveInfo(root).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    error = "L2 cache directory requires an NTFS volume";
                    return false;
                }
                var info = new DirectoryInfo(directory);
                if (!info.Exists) { error = "directory does not exist"; return false; }
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl,
                    inherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                    inherit, PropagationFlags.None, AccessControlType.Allow));
                SecurityIdentifier? testSid = TestAdditionalAllowedSid;
                if (testSid != null)
                    security.AddAccessRule(new FileSystemAccessRule(testSid, FileSystemRights.FullControl,
                        inherit, PropagationFlags.None, AccessControlType.Allow));
                info.SetAccessControl(security);
                DirectorySecurity actual = info.GetAccessControl(AccessControlSections.Access);
                if (!actual.AreAccessRulesProtected) { error = "DACL inheritance was not disabled"; return false; }
                var rules = actual.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
                foreach (AccessRule rule in rules)
                {
                    var fsRule = (FileSystemAccessRule)rule;
                    var sid = (SecurityIdentifier)fsRule.IdentityReference;
                    if (sid != administrators && sid != system && sid != TestAdditionalAllowedSid)
                    {
                        error = "an unexpected principal remains in the DACL";
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }
    }
}
