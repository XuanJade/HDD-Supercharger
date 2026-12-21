// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// FlyDisk is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with FlyDisk.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using FlyDisk.Localization;

namespace FlyDisk.Engine
{
    /// <summary>
    /// W8.4：本地 iSCSI 访问控制凭据。用户名固定为 <c>FlyDisk</c>，密钥为 16 位随机字母数字
    /// （Windows CHAP 要求 12–16 字节，且必须能按 ANSI 字节发送）。
    ///
    /// **密钥只在内存与 DPAPI 密文里出现**：不写日志、不进诊断报告、不放到异常消息里。
    /// </summary>
    internal sealed record IscsiCredential(string Username, string Secret)
    {
        /// <summary>FD-019：record 的默认 ToString 会把 Secret 输出到日志/异常；必须显式脱敏。</summary>
        public override string ToString() => $"IscsiCredential {{ Username = {Username}, Secret = <redacted> }}";
    }

    /// <summary>
    /// 本地 iSCSI 凭据读取 / 保存 / 启用 CHAP 失败。消息已本地化且不包含密钥原文；
    /// TargetService 启动路径遇到它会中止启动（绝不静默退回无认证）。
    /// </summary>
    public sealed class IscsiCredentialException : Exception
    {
        public IscsiCredentialException(string message) : base(message) { }
        public IscsiCredentialException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>
    /// 本地 iSCSI CHAP 凭据存储（W8.4）。
    ///
    /// * 默认文件：<c>%ProgramData%\FlyDisk\iscsi-chap.dat</c>；
    /// * 内容：用 Windows DPAPI（<c>CRYPTPROTECT_LOCAL_MACHINE</c>）加密的 UTF-8 载荷
    ///   （<c>FDCHAP1\n用户名\n密钥</c>），文件系统权限只授予 Administrators 与 SYSTEM；
    /// * 写入：先写临时文件并 fsync，再原子替换；ACL 设置失败只记诊断日志、不中断保存；
    /// * 首次启动（文件不存在）自动生成；**文件存在但损坏 / 解密失败一律报错，不静默换新密钥**；
    /// * 密钥不落日志、不进报告，异常消息只含错误原因与文件路径。
    ///
    /// 测试钩子（<see cref="PathOverride"/> / <see cref="MemoryFileOverride"/>）仅用于无管理员环境：
    /// 使用任一覆盖时**不会**尝试修改真实文件 ACL，也不会碰真实 <c>%ProgramData%</c> 路径。
    /// </summary>
    internal static class IscsiCredentialStore
    {
        #region 常量与测试覆盖

        /// <summary>CHAP 用户名常量（手动挂载时填它）。</summary>
        internal const string Username = "FlyDisk";

        /// <summary>同 <see cref="Username"/> 的别名，方便调用方按语义取名。</summary>
        internal const string DefaultUsername = Username;

        /// <summary>自动生成的密钥长度（字符 = ASCII 字节）；Windows CHAP 允许 12–16 字节。</summary>
        internal const int SecretLength = 16;
        internal const int MinSecretLength = 12;
        internal const int MaxSecretLength = 16;

        /// <summary>凭据文件名（位于 %ProgramData%\FlyDisk\ 下）。</summary>
        internal const string FileName = "iscsi-chap.dat";

        private const string TempSuffix = ".tmp";
        private const string PayloadMagic = "FDCHAP1";

        // 字母数字但不含容易看错的 0/O/1/l/I：仍是纯字母数字，16 位足够，且方便用户从屏幕照抄。
        private const string SecretAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

        /// <summary>DPAPI：本机范围（同一台机器上的管理员可解密；换机不可解）。</summary>
        internal const uint CRYPTPROTECT_LOCAL_MACHINE = 0x00000004;
        /// <summary>DPAPI：禁止弹出任何交互 UI（服务/后台路径必须带）。</summary>
        internal const uint CRYPTPROTECT_UI_FORBIDDEN = 0x00000001;
        internal const uint ProtectFlags = CRYPTPROTECT_LOCAL_MACHINE | CRYPTPROTECT_UI_FORBIDDEN;
        internal const uint UnprotectFlags = CRYPTPROTECT_UI_FORBIDDEN;

        /// <summary>
        /// 测试用路径覆盖：非 null 时 <see cref="CredentialPath"/> 改用它，且保存时**不**修改 ACL。
        /// 生产代码不设置它。
        /// </summary>
        internal static string? PathOverride { get; set; }

        /// <summary>
        /// 测试用内存文件覆盖：非 null 时把该字节数组当作 <c>iscsi-chap.dat</c> 的内容，
        /// 读写都不碰磁盘（也不修改 ACL）。空数组视为“文件存在但为空 ⇒ 损坏”。
        /// 生产代码不设置它。
        /// </summary>
        internal static byte[]? MemoryFileOverride { get; set; }

        /// <summary>当前是否使用了测试覆盖（此时不触碰真实路径与真实 ACL）。</summary>
        internal static bool IsOverridden => PathOverride != null || MemoryFileOverride != null;

        /// <summary>FD-019：仅测试用——替代真实文件 ACL 应用结果（不碰真实 ProgramData 路径）。</summary>
        internal static Func<string, (bool Ok, string Error)>? FileAclTestHook { get; set; }

        private static bool ApplyCredentialFileAcl(string path, out string error)
        {
            Func<string, (bool Ok, string Error)>? hook = FileAclTestHook;
            if (hook != null)
            {
                var result = hook(path);
                error = result.Error;
                return result.Ok;
            }
            return TryApplyFileAcl(path, out error);
        }

        /// <summary>默认凭据路径：<c>%ProgramData%\FlyDisk\iscsi-chap.dat</c>。</summary>
        internal static string DefaultCredentialPath
        {
            get
            {
                string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (string.IsNullOrWhiteSpace(programData))
                {
                    programData = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData";
                }
                return Path.Combine(programData, "FlyDisk", FileName);
            }
        }

        /// <summary>当前生效的凭据路径（测试覆盖优先）。</summary>
        internal static string CredentialPath => PathOverride ?? DefaultCredentialPath;

        #endregion

        #region 程序内 API

        /// <summary>生成 16 位随机字母数字密钥（符合 Windows CHAP 12–16 字节限制）。</summary>
        internal static string GenerateSecret()
        {
            char[] chars = new char[SecretLength];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = SecretAlphabet[RandomNumberGenerator.GetInt32(SecretAlphabet.Length)];
            }
            return new string(chars);
        }

        /// <summary>
        /// 严格加载现有凭据：文件不存在 / 损坏 / 解密失败都抛 <see cref="IscsiCredentialException"/>。
        /// 不创建文件。
        /// </summary>
        internal static IscsiCredential Load() => LoadCore();

        /// <summary>加载现有凭据；失败返回 false 与可读原因（不抛）。</summary>
        internal static bool TryLoad(out IscsiCredential? credential, out string error)
        {
            try
            {
                credential = LoadCore();
                error = string.Empty;
                return true;
            }
            catch (IscsiCredentialException ex)
            {
                credential = null;
                error = ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                credential = null;
                error = Locale.T("engine.iscsiCredential.loadFailed", ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 加载或首次创建：凭据文件不存在时生成新密钥并保存；**文件存在但读不出/损坏时抛异常**，
        /// 不会静默替换已有密钥。保存失败同样抛 <see cref="IscsiCredentialException"/>。
        /// </summary>
        internal static IscsiCredential LoadOrCreate()
        {
            // 内存覆盖一律视为“文件存在”：由 LoadCore 判损坏（便于测试坏文件路径）。
            if (MemoryFileOverride != null) return LoadCore();

            string path = CredentialPath;
            if (File.Exists(path)) return LoadCore();

            var credential = new IscsiCredential(Username, GenerateSecret());
            SaveCore(credential);
            LogService.DebugFile(
                $"iSCSI 凭据存储：已生成本地访问密钥（用户名 {Username}，长度 {credential.Secret.Length}），文件 {path}");
            return credential;
        }

        /// <summary>加载或创建；失败返回 false 与可读原因（不抛）。</summary>
        internal static bool TryLoadOrCreate(out IscsiCredential? credential, out string error)
        {
            try
            {
                credential = LoadOrCreate();
                error = string.Empty;
                return true;
            }
            catch (IscsiCredentialException ex)
            {
                credential = null;
                error = ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                credential = null;
                error = Locale.T("engine.iscsiCredential.loadFailed", ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 重置密钥：生成新的 16 位随机密钥并原子覆盖保存，旧密钥立即失效。
        /// 保存失败抛异常且旧文件保持不变。
        /// </summary>
        internal static IscsiCredential Reset()
        {
            var credential = new IscsiCredential(Username, GenerateSecret());
            SaveCore(credential);
            LogService.DebugFile(
                $"iSCSI 凭据存储：已重置本地访问密钥（用户名 {Username}，长度 {credential.Secret.Length}），文件 {(MemoryFileOverride != null ? "<memory>" : CredentialPath)}");
            return credential;
        }

        /// <summary>重置密钥；失败返回 false 与可读原因（不抛），旧密钥保持不变。</summary>
        internal static bool TryReset(out IscsiCredential? credential, out string error)
        {
            try
            {
                credential = Reset();
                error = string.Empty;
                return true;
            }
            catch (IscsiCredentialException ex)
            {
                credential = null;
                error = ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                credential = null;
                error = Locale.T("engine.iscsiCredential.saveFailed", ex.Message);
                return false;
            }
        }

        /// <summary>保存指定凭据（测试与未来迁移用；生产路径用 <see cref="LoadOrCreate"/> / <see cref="Reset"/>）。</summary>
        internal static void Save(IscsiCredential credential) => SaveCore(credential);

        #endregion

        #region 加密 / 解密（DPAPI，internal 可测）

        /// <summary>用 DPAPI（本机范围）加密字节；失败抛 <see cref="Win32Exception"/>。</summary>
        internal static byte[] Encrypt(byte[] plaintext)
        {
            ArgumentNullException.ThrowIfNull(plaintext);
            return Protect(plaintext, protect: true);
        }

        /// <summary>用 DPAPI 解密字节；失败抛 <see cref="Win32Exception"/>。</summary>
        internal static byte[] Decrypt(byte[] ciphertext)
        {
            ArgumentNullException.ThrowIfNull(ciphertext);
            if (ciphertext.Length == 0) throw new ArgumentException("ciphertext is empty", nameof(ciphertext));
            return Protect(ciphertext, protect: false);
        }

        private static byte[] Protect(byte[] data, bool protect)
        {
            IntPtr inPtr = Marshal.AllocHGlobal(Math.Max(1, data.Length));
            try
            {
                if (data.Length > 0) Marshal.Copy(data, 0, inPtr, data.Length);
                DATA_BLOB input = new() { cbData = data.Length, pbData = inPtr };
                DATA_BLOB output = default;
                bool ok = protect
                    ? CryptProtectData(ref input, "FlyDisk local iSCSI CHAP credential", IntPtr.Zero,
                        IntPtr.Zero, IntPtr.Zero, ProtectFlags, out output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        IntPtr.Zero, UnprotectFlags, out output);
                if (!ok)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                try
                {
                    byte[] result = new byte[output.cbData];
                    if (output.cbData > 0 && output.pbData != IntPtr.Zero)
                    {
                        Marshal.Copy(output.pbData, result, 0, output.cbData);
                    }
                    return result;
                }
                finally
                {
                    if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
                }
            }
            finally
            {
                // 不把明文/密文留在非托管堆：清零后释放（失败也不影响主流程）。
                try
                {
                    if (data.Length > 0) Marshal.Copy(new byte[data.Length], 0, inPtr, data.Length);
                }
                catch
                {
                    // 尽力清零
                }
                Marshal.FreeHGlobal(inPtr);
            }
        }

        #endregion

        #region 读写实现

        private static IscsiCredential LoadCore()
        {
            byte[] ciphertext;
            string source;
            if (MemoryFileOverride != null)
            {
                ciphertext = (byte[])MemoryFileOverride.Clone();
                source = "<memory>";
            }
            else
            {
                source = CredentialPath;
                if (!File.Exists(source))
                {
                    throw new IscsiCredentialException(Locale.T("engine.iscsiCredential.notFound", source));
                }
                try
                {
                    ciphertext = File.ReadAllBytes(source);
                }
                catch (Exception ex)
                {
                    throw new IscsiCredentialException(
                        Locale.T("engine.iscsiCredential.loadFailed", ex.Message), ex);
                }
            }

            if (ciphertext.Length == 0)
            {
                throw new IscsiCredentialException(Locale.T("engine.iscsiCredential.corrupt", source));
            }

            byte[] plaintext;
            try
            {
                plaintext = Decrypt(ciphertext);
            }
            catch (Exception ex)
            {
                throw new IscsiCredentialException(
                    Locale.T("engine.iscsiCredential.decryptFailed", ex.Message), ex);
            }

            try
            {
                string text = Encoding.UTF8.GetString(plaintext);
                string[] lines = text.Split('\n');
                if (lines.Length != 3 || lines[0].TrimEnd('\r') != PayloadMagic)
                {
                    throw new IscsiCredentialException(Locale.T("engine.iscsiCredential.corrupt", source));
                }

                string username = lines[1].TrimEnd('\r');
                string secret = lines[2].TrimEnd('\r');
                if (!IsValidUsername(username) || !IsValidSecret(secret))
                {
                    throw new IscsiCredentialException(Locale.T("engine.iscsiCredential.corrupt", source));
                }
                return new IscsiCredential(username, secret);
            }
            finally
            {
                Array.Clear(plaintext, 0, plaintext.Length);
            }
        }

        private static void SaveCore(IscsiCredential credential)
        {
            ArgumentNullException.ThrowIfNull(credential);
            if (!IsValidUsername(credential.Username) || !IsValidSecret(credential.Secret))
            {
                throw new IscsiCredentialException(
                    Locale.T("engine.iscsiCredential.invalidCredential", "username/secret"));
            }

            byte[] plaintext = Encoding.UTF8.GetBytes(
                $"{PayloadMagic}\n{credential.Username}\n{credential.Secret}");
            byte[] ciphertext;
            try
            {
                ciphertext = Encrypt(plaintext);
            }
            finally
            {
                Array.Clear(plaintext, 0, plaintext.Length);
            }

            // 内存覆盖：把密文放回覆盖字节数组，不碰磁盘/ACL（无管理员测试用）。
            if (MemoryFileOverride != null)
            {
                MemoryFileOverride = ciphertext;
                return;
            }

            string path = CredentialPath;
            string? directory = Path.GetDirectoryName(path);
            try
            {
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                throw new IscsiCredentialException(
                    Locale.T("engine.iscsiCredential.saveFailed", ex.Message), ex);
            }

            string tempPath = path + TempSuffix;
            // FD-019：默认路径的 ACL 失败必须拒绝保存（fail-closed）。测试路径（PathOverride）默认不碰 ACL；
            // FileAclTestHook 可在测试路径上模拟 ACL 结果。
            bool enforceAcl = !IsOverridden || FileAclTestHook != null;
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    // 先收紧空临时文件的 ACL，再写密文：不能先把受 DPAPI 保护的密文写进继承 ACL 的文件。
                    if (enforceAcl && !ApplyCredentialFileAcl(tempPath, out string tempAclError))
                    {
                        throw new IscsiCredentialException(Locale.T("engine.iscsiCredential.saveFailed",
                            "ACL收紧失败，已拒绝保存: " + tempAclError));
                    }
                    stream.Write(ciphertext, 0, ciphertext.Length);
                    stream.Flush(flushToDisk: true);
                }

                // 写完后再次收紧（防御释放句柄后被替换/重建），失败仍拒绝替换目标。
                if (enforceAcl && !ApplyCredentialFileAcl(tempPath, out string tempAclError2))
                {
                    throw new IscsiCredentialException(Locale.T("engine.iscsiCredential.saveFailed",
                        "ACL收紧失败，已拒绝保存: " + tempAclError2));
                }

                File.Move(tempPath, path, overwrite: true);

                // 替换后再确认一次（某些文件系统在替换时会重建目标）；失败不再静默继续。
                if (enforceAcl && !ApplyCredentialFileAcl(path, out string destAclError))
                {
                    throw new IscsiCredentialException(Locale.T("engine.iscsiCredential.saveFailed",
                        "目标 ACL收紧失败，保存不安全: " + destAclError));
                }
            }
            catch (Exception ex)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // 清理临时文件失败不影响报错
                }
                throw new IscsiCredentialException(
                    Locale.T("engine.iscsiCredential.saveFailed", ex.Message), ex);
            }
        }

        private static bool IsValidUsername(string? value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 255) return false;
            foreach (char c in value)
            {
                if (c < 0x20 || c > 0x7E || c == ':') return false;
            }
            return true;
        }

        private static bool IsValidSecret(string? value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            if (value.Length < MinSecretLength || value.Length > MaxSecretLength) return false;
            foreach (char c in value)
            {
                if (c <= 0x20 || c > 0x7E) return false;
            }
            return true;
        }

        #endregion

        #region 文件 ACL（仅 Administrators + SYSTEM）

        /// <summary>
        /// 把文件 ACL 收紧为“仅 Administrators 与 SYSTEM 完全控制”，并禁用继承。
        /// 失败（例如当前进程非提权、文件系统不支持）返回 false，由 SaveCore fail-closed 拒绝保存。
        /// </summary>
        internal static bool TryApplyFileAcl(string path, out string error)
        {
            error = string.Empty;
            try
            {
                var security = new FileSecurity();
                var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(
                    administrators, FileSystemRights.FullControl,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(
                    system, FileSystemRights.FullControl,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                new FileInfo(path).SetAccessControl(security);
                return true;
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                LogService.DebugFile($"iSCSI 凭据存储：设置文件 ACL 失败（按 FD-019 fail-closed，拒绝保存）：{error}");
                return false;
            }
        }

        #endregion

        #region Win32 API（DPAPI）

        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        #endregion
    }
}
