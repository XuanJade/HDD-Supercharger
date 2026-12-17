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
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// W8.4：「本地 iSCSI 访问密钥」模态窗口。
    ///
    /// 显示 CHAP 用户名（固定 FlyDisk）与 16 位随机密钥（默认遮蔽，可显示 / 复制），
    /// 并允许在**没有加速会话**时二次确认后重置密钥。密钥不写入日志或诊断报告；
    /// 持久化由 <see cref="IscsiCredentialStore"/> 负责（DPAPI 本机加密 + 文件 ACL）。
    /// </summary>
    internal sealed class IscsiCredentialForm : ThemedForm, ILocalizable
    {
        private readonly Func<bool>? _isAccelerating;
        private IscsiCredential _credential;
        private bool _secretVisible;
        private string _statusKey = string.Empty;

        private readonly AntdUI.Label _lblIntro = new();
        private readonly AntdUI.Panel _card = new();
        private readonly AntdUI.Label _lblUsername = new();
        private readonly AntdUI.Input _txtUsername = new();
        private readonly AntdUI.Label _lblSecret = new();
        private readonly AntdUI.Input _txtSecret = new();
        private readonly AntdUI.Button _btnShow = new();
        private readonly AntdUI.Button _btnCopy = new();
        private readonly AntdUI.Label _lblStatus = new();
        private readonly AntdUI.Label _lblNote = new();
        private readonly AntdUI.Button _btnReset = new();
        private readonly AntdUI.Label _lblResetHint = new();
        private readonly AntdUI.Button _btnClose = new();

        public Dictionary<string, List<Control>> TextBindings { get; } = new();

        /// <summary>
        /// 打开模态窗口。先加载 / 首次创建凭据（失败按 T2 失败弹窗，不抛）；
        /// <paramref name="isAccelerating"/> 用于兜底检查“运行中不可重置”（为 null 时按未加速处理，
        /// 设置页本身只在未加速时可打开）。
        /// </summary>
        internal static void Run(IWin32Window? owner, Func<bool>? isAccelerating = null)
        {
            IscsiCredential credential;
            try
            {
                credential = IscsiCredentialStore.LoadOrCreate();
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"iSCSI 凭据窗口：加载凭据失败：{ex.Message}");
                Dialogs.Fail(owner, Locale.T("cred.loadFailedTitle"), Locale.T("cred.loadFailed", ex.Message));
                return;
            }

            using var form = new IscsiCredentialForm(credential, isAccelerating);
            if (owner == null)
            {
                form.StartPosition = FormStartPosition.CenterScreen;
                form.ShowDialog();
            }
            else
            {
                form.ShowDialog(owner);
            }
        }

        internal IscsiCredentialForm(IscsiCredential credential, Func<bool>? isAccelerating = null)
        {
            _credential = credential ?? throw new ArgumentNullException(nameof(credential));
            _isAccelerating = isAccelerating;

            // 显式像素布局：按 DPI 缩放；窗口固定大小，避免内容被拉散。
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(700, 576);

            BuildLayout();
            BindStaticText();
            LocalizationManager.Apply(this);
            UIThemeHelper.ApplyDpiScale(this);
        }

        private void BuildLayout()
        {
            _lblIntro.Location = new Point(20, 14);
            _lblIntro.Size = new Size(660, 90);
            _lblIntro.AutoSize = false;
            _lblIntro.TextMultiLine = true;
            _lblIntro.TextAlign = ContentAlignment.TopLeft;
            _lblIntro.Tag = "ui:secondary";
            Controls.Add(_lblIntro);

            _card.Location = new Point(20, 110);
            _card.Size = new Size(660, 232);
            _card.Tag = "ui:card";

            _lblUsername.Location = new Point(20, 16);
            _lblUsername.Size = new Size(620, 24);
            _lblUsername.AutoSize = false;
            _lblUsername.TextAlign = ContentAlignment.MiddleLeft;
            _lblUsername.Tag = "ui:secondary";

            _txtUsername.Location = new Point(20, 42);
            _txtUsername.Size = new Size(620, 38);
            _txtUsername.ReadOnly = true;
            _txtUsername.Text = _credential.Username;

            _lblSecret.Location = new Point(20, 92);
            _lblSecret.Size = new Size(620, 24);
            _lblSecret.AutoSize = false;
            _lblSecret.TextAlign = ContentAlignment.MiddleLeft;
            _lblSecret.Tag = "ui:secondary";

            _txtSecret.Location = new Point(20, 118);
            _txtSecret.Size = new Size(430, 38);
            _txtSecret.ReadOnly = true;

            _btnShow.Location = new Point(462, 118);
            _btnShow.Size = new Size(82, 38);
            _btnShow.Click += btnShow_Click;
            _btnCopy.Location = new Point(554, 118);
            _btnCopy.Size = new Size(86, 38);
            _btnCopy.Click += btnCopy_Click;

            _lblStatus.Location = new Point(20, 170);
            _lblStatus.Size = new Size(620, 44);
            _lblStatus.AutoSize = false;
            _lblStatus.TextMultiLine = true;
            _lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            _lblStatus.Tag = "ui:secondary";

            _card.Controls.Add(_lblUsername);
            _card.Controls.Add(_txtUsername);
            _card.Controls.Add(_lblSecret);
            _card.Controls.Add(_txtSecret);
            _card.Controls.Add(_btnShow);
            _card.Controls.Add(_btnCopy);
            _card.Controls.Add(_lblStatus);
            Controls.Add(_card);

            _lblNote.Location = new Point(20, 356);
            _lblNote.Size = new Size(660, 68);
            _lblNote.AutoSize = false;
            _lblNote.TextMultiLine = true;
            _lblNote.TextAlign = ContentAlignment.TopLeft;
            _lblNote.Tag = "ui:secondary";
            Controls.Add(_lblNote);

            _btnReset.Location = new Point(20, 438);
            _btnReset.Size = new Size(150, 38);
            _btnReset.Click += btnReset_Click;
            Controls.Add(_btnReset);

            _lblResetHint.Location = new Point(182, 436);
            _lblResetHint.Size = new Size(498, 66);
            _lblResetHint.AutoSize = false;
            _lblResetHint.TextMultiLine = true;
            _lblResetHint.TextAlign = ContentAlignment.TopLeft;
            _lblResetHint.Tag = "ui:secondary";
            Controls.Add(_lblResetHint);

            _btnClose.Location = new Point(568, 512);
            _btnClose.Size = new Size(112, 40);
            _btnClose.Type = AntdUI.TTypeMini.Primary;
            _btnClose.DialogResult = DialogResult.Cancel;
            Controls.Add(_btnClose);
            CancelButton = _btnClose;
        }

        private void BindStaticText()
        {
            Bind("cred.title", this);
            Bind("cred.intro", _lblIntro);
            Bind("cred.username", _lblUsername);
            Bind("cred.secret", _lblSecret);
            Bind("cred.copy", _btnCopy);
            Bind("cred.reset", _btnReset);
            Bind("cred.close", _btnClose);
        }

        private void Bind(string key, params Control[] controls)
        {
            if (!TextBindings.TryGetValue(key, out List<Control>? list))
            {
                list = new List<Control>();
                TextBindings[key] = list;
            }
            list.AddRange(controls);
        }

        /// <summary>动态文本：密钥遮罩状态、存储路径、重置可用性、状态提示（语言切换时重刷）。</summary>
        public void ApplyDynamicText()
        {
            Text = Locale.T("cred.title");
            _lblNote.Text = Locale.T("cred.storageNote", IscsiCredentialStore.CredentialPath);
            ApplySecretText();
            UpdateResetAvailability();
            UpdateStatus();
        }

        private void ApplySecretText()
        {
            _txtSecret.Text = _secretVisible
                ? _credential.Secret
                : new string('•', _credential.Secret.Length);
            _btnShow.Text = Locale.T(_secretVisible ? "cred.hide" : "cred.show");
        }

        private void UpdateStatus()
        {
            _lblStatus.Text = Locale.T(_statusKey.Length == 0 ? "cred.statusReady" : _statusKey);
        }

        private void UpdateResetAvailability()
        {
            bool running = IsAccelerating();
            _btnReset.Enabled = !running;
            _lblResetHint.Text = Locale.T(running ? "cred.resetWhileRunning" : "cred.resetHint");
        }

        /// <summary>兜底检查：查询失败按“运行中”处理（宁可不给重置，也不在会话运行时换密钥）。</summary>
        private bool IsAccelerating()
        {
            try
            {
                return _isAccelerating?.Invoke() == true;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"iSCSI 凭据窗口：查询加速状态失败（按运行中处理，禁止重置）：{ex.Message}");
                return true;
            }
        }

        private void btnShow_Click(object? sender, EventArgs e)
        {
            _secretVisible = !_secretVisible;
            ApplySecretText();
        }

        private void btnCopy_Click(object? sender, EventArgs e)
        {
            try
            {
                Clipboard.SetText(_credential.Secret);
                _statusKey = "cred.copied";
                UpdateStatus();
            }
            catch (Exception ex)
            {
                // 剪贴板可能被其它进程占用：只提示，不让异常冒泡。日志里不含密钥。
                LogService.DebugFile($"iSCSI 凭据窗口：复制到剪贴板失败（已忽略）：{ex.GetType().Name}: {ex.Message}");
                Dialogs.Fail(this, Locale.T("cred.copyFailedTitle"), Locale.T("cred.copyFailed", ex.Message));
            }
        }

        private void btnReset_Click(object? sender, EventArgs e)
        {
            // 兜底再查一次：打开窗口后若已有加速会话，拒绝重置
            if (IsAccelerating())
            {
                UpdateResetAvailability();
                Dialogs.Notice(this, Locale.T("cred.resetBlockedTitle"), Locale.T("cred.resetBlocked"));
                return;
            }

            if (!Dialogs.Confirm(this, Locale.T("cred.resetConfirmTitle"), Locale.T("cred.resetConfirmBody")))
            {
                return;
            }

            try
            {
                _credential = IscsiCredentialStore.Reset();
                _secretVisible = false;
                _statusKey = "cred.resetDone";
                ApplySecretText();
                UpdateStatus();
            }
            catch (Exception ex)
            {
                // 重置失败时旧文件保持不变；界面继续显示旧密钥。
                LogService.DebugFile($"iSCSI 凭据窗口：重置密钥失败：{ex.Message}");
                Dialogs.Fail(this, Locale.T("cred.resetFailedTitle"), Locale.T("cred.resetFailed", ex.Message));
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // 统一上色 / 圆角 / 字体后再刷一次动态文本，确保遮罩与提示不被主题层覆盖。
            UIThemeHelper.Apply(this);
            ApplyDynamicText();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            UpdateResetAvailability();
        }
    }
}
