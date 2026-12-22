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
using System.Drawing;
using System.Windows.Forms;
using FlyDisk.Localization;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 全程序统一的弹窗外壳（见 docs/停机改造与占用查询_施工计划.md §8）。
    ///
    /// 五类模板对应用户要做的五种决定，避免同一个"操作没做成"在不同窗口里长出不同形状：
    /// * <see cref="Notice"/> —— T1 告知：操作**没有执行**（前提不满足），Warning + OK；
    /// * <see cref="Fail"/>   —— T2 失败：已尝试但未完成，Error + OK；
    /// * <see cref="Confirm"/>—— T3 确认：即将执行动作，Warning + YesNo，默认"否"；
    /// * <see cref="Proceed"/>—— T3 的"继续/取消"变体，Warning + OKCancel，默认"取消"；
    /// * <see cref="Choose"/> —— T4 分支：两个或三个选项**各有后果**，自绘按钮。
    ///
    /// 正文的排版约定（由调用方拼，见 <see cref="Body"/>）：结论一句 → 空行 → 明细 → 空行 →
    /// 以"请"打头的收尾句；后果段落以 ⚠️ 打头。
    ///
    /// **分支框的三条硬规则**（T4）：
    /// 1. 不设默认按钮，Enter 不触发任何分支；
    /// 2. 选项按"代价从低到高"从左到右排列，**最右固定是"什么都不做"**；
    /// 3. 关闭（X）与 Esc 都等于"什么都不做"，调用方永远拿得到一个确定的取消下标。
    /// </summary>
    internal static class Dialogs
    {
        // FD-048：当前正在显示的分支框（只在 UI 线程 Choose/ChooseDanger 中登记，供 Windows 关机时关掉）。
        private static Form? _activeChoiceForm;

        /// <summary>
        /// FD-048：Windows 关机收尾用。结束正在等用户作答的分支框，避免模态框拖住关机；
        /// 回调会按“停止等待”处理，真正的停止仍由 TryStopForShutdown 的关机信号推动。
        /// </summary>
        public static void CancelActiveChoice()
        {
            Form? form = _activeChoiceForm;
            if (form == null || form.IsDisposed) return;
            try
            {
                if (form.InvokeRequired) form.BeginInvoke(new Action(form.Close));
                else form.Close();
            }
            catch { /* 关机收尾中；已释放/句柄已销毁的框无需再处理 */ }
        }

        #region T1 / T2 / T3

        /// <summary>T1 告知：操作没有执行。用户不需要决策，只需要知道原因与出口。</summary>
        public static void Notice(IWin32Window? owner, string title, string body)
        {
            Show(owner, body, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>T2 失败：操作已尝试但未完成。</summary>
        public static void Fail(IWin32Window? owner, string title, string body)
        {
            Show(owner, body, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        /// <summary>T3 确认：即将执行动作。<c>true</c> = 用户确认执行。</summary>
        public static bool Confirm(IWin32Window? owner, string title, string body)
        {
            return Show(owner, body, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }

        /// <summary>T3 的"继续 / 取消"变体（实验性、风险提示）。<c>true</c> = 继续。</summary>
        public static bool Proceed(IWin32Window? owner, string title, string body)
        {
            return Show(owner, body, title, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK;
        }

        /// <summary>
        /// 统一出口：owner 为空时退回无 owner 的 <c>MessageBox</c>（只有崩溃兜底会走到）。
        /// 确认类一律把默认按钮压在保守项上。
        /// </summary>
        private static DialogResult Show(IWin32Window? owner, string body, string title,
            MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            owner = VisibleOwner(owner);
            // FD-029：icon 不再丢弃——传给 MessageForm 决定标题色（Warning 告知 / Error 失败）。

            // 确认框把默认焦点压在"否 / 取消"上：误按回车不该替用户做决定。
            // FlowDirection=RightToLeft：数组第一项排最右，所以"否 / 取消"放最右。
            MessageForm.ButtonSpec[] specs;
            DialogResult defaultResult;
            DialogResult cancelResult;
            if (buttons == MessageBoxButtons.YesNo)
            {
                specs = new[]
                {
                    new MessageForm.ButtonSpec(Locale.T("dialog.no"), DialogResult.No, false, true),
                    new MessageForm.ButtonSpec(Locale.T("dialog.yes"), DialogResult.Yes, true, false),
                };
                defaultResult = DialogResult.No;
                cancelResult = DialogResult.No;
            }
            else if (buttons == MessageBoxButtons.OKCancel)
            {
                specs = new[]
                {
                    new MessageForm.ButtonSpec(Locale.T("dialog.cancel"), DialogResult.Cancel, false, true),
                    new MessageForm.ButtonSpec(Locale.T("dialog.ok"), DialogResult.OK, true, false),
                };
                defaultResult = DialogResult.Cancel;
                cancelResult = DialogResult.Cancel;
            }
            else
            {
                specs = new[]
                {
                    new MessageForm.ButtonSpec(Locale.T("dialog.ok"), DialogResult.OK, true, true),
                };
                defaultResult = DialogResult.OK;
                cancelResult = DialogResult.OK;
            }

            using var form = new MessageForm(title, body, specs, defaultResult, cancelResult, icon);
            form.StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
            return owner == null ? form.ShowDialog() : form.ShowDialog(owner);
        }

        /// <summary>
        /// FD-146：owner 已隐藏（缩到托盘）或最小化时，模态框不能再挂在这个 owner 上
        /// （CenterParent 会按不可见窗口定位，弹窗可能落在屏幕外/其它窗口后面）；改传 null → 用 CenterScreen。
        /// </summary>
        internal static IWin32Window? VisibleOwner(IWin32Window? owner)
        {
            if (owner is Control control)
            {
                if (control.IsDisposed || control.Disposing) return null;
                if (!control.Visible) return null;
                if (owner is Form form && form.WindowState == FormWindowState.Minimized) return null;
            }
            return owner;
        }

        #endregion

        #region T4 分支

        /// <summary>
        /// 分支选择框：<paramref name="choices"/> 按"代价从低到高"排列，**最后一项必须是
        /// "什么都不做"**（确认、取消、中止启动、退出程序之类）。返回用户选中的下标；
        /// 点 X / 按 Esc / 无法显示时一律返回最后一项的下标。
        /// </summary>
        public static int Choose(IWin32Window? owner, string title, string body, params string[] choices)
        {
            if (choices.Length < 2)
                throw new ArgumentException("分支框至少需要两个选项（最后一项是\"什么都不做\"）。", nameof(choices));

            owner = VisibleOwner(owner);
            using var form = new ChoiceForm(title, body, choices);
            // 启动阶段（还没有主窗口）owner 为 null：CenterParent 会退化成默认位置，看起来没居中
            form.StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
            _activeChoiceForm = form;
            try
            {
                if (owner != null) form.ShowDialog(owner);
                else form.ShowDialog();
                return form.ChosenIndex;
            }
            finally
            {
                if (ReferenceEquals(_activeChoiceForm, form)) _activeChoiceForm = null;
            }
        }

        /// <summary>
        /// W8.2-1 T6 强警告对话框：深红/浅红危险配色，仍然不设默认按钮、最右固定“先终止/什么都不做”，
        /// 关闭/Esc 同义。调用方必须按后果顺序传入选项，最后一项是保守/终止项。
        /// </summary>
        public static int ChooseDanger(IWin32Window? owner, string title, string body, params string[] choices)
        {
            if (choices.Length < 2)
                throw new ArgumentException("强警告框至少需要两个选项（最后一项是\"什么都不做\"）。", nameof(choices));

            owner = VisibleOwner(owner);
            using var form = new ChoiceForm(title, body, choices, danger: true);
            form.StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
            _activeChoiceForm = form;
            try
            {
                if (owner != null) form.ShowDialog(owner);
                else form.ShowDialog();
                return form.ChosenIndex;
            }
            finally
            {
                if (ReferenceEquals(_activeChoiceForm, form)) _activeChoiceForm = null;
            }
        }

        /// <summary>
        /// W8.2-10（B-2）：红字强确认（危险配色、不设默认按钮、取消为最右保守项）。
        /// 返回 true = 用户明确选择继续。
        /// </summary>
        public static bool ConfirmDanger(IWin32Window? owner, string title, string body, string? confirmText = null)
        {
            owner = VisibleOwner(owner);
            // 不同场景的“继续”后果不同：调用方可提供专门按钮文案；缺省仍是原「仍然启动」。
            using var form = new ChoiceForm(title, body,
                new[] { confirmText ?? Locale.T("dialog.continueAnyway"), Locale.T("dialog.cancel") }, danger: true);
            form.StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
            if (owner != null) form.ShowDialog(owner);
            else form.ShowDialog();
            return form.ChosenIndex == 0;
        }

        /// <summary>
        /// 自绘的分支框。正文用只读文本框（可选中复制，长原因不会撑爆窗口），
        /// 按钮从右往左排：最右是"什么都不做"。
        /// </summary>
        private sealed class ChoiceForm : AntdUI.Window
        {
            /// <summary>用户选择的下标；默认就是最后一项（关闭 = 什么都不做）</summary>
            public int ChosenIndex { get; private set; }

            private readonly AntdUI.PageHeader _header = new();
            private readonly AntdUI.Input _body = new();
            private AntdUI.Button? _cancelButton;
            private AntdUI.Button? _dangerButton;

            public ChoiceForm(string title, string body, string[] choices, bool danger = false)
            {
                ChosenIndex = choices.Length - 1;

                Text = title;
                AutoScaleMode = AutoScaleMode.Dpi;
                AutoScaleDimensions = new SizeF(96F, 96F);
                ClientSize = new Size(600, 370);
                FormBorderStyle = FormBorderStyle.None;
                MaximizeBox = false;
                MinimizeBox = false;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.CenterParent;
                Icon = AppIcon.Current;

                _header.Dock = DockStyle.Top;
                _header.Height = 54;
                _header.Text = title;
                _header.ShowButton = true;
                _header.ShowIcon = true;
                _header.MaximizeBox = false;
                _header.MinimizeBox = false;
                _header.DragMove = true;
                try { _header.Icon = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响 */ }

                _body.Location = new Point(14, 70);
                _body.Size = new Size(572, 218);
                _body.Multiline = true;
                _body.ReadOnly = true;
                _body.WordWrap = true;
                _body.AutoScroll = true;
                _body.TabStop = false;
                _body.Tag = "ui:detail";
                _body.Text = body;
                Controls.Add(_body);
                Controls.Add(_header);

                // FD-029/FD-156：按文本动态宽度；一行放不下就换行并增加窗体高度，
                // 不再固定 132px 让长文案（英文/带说明的选项）被裁掉。
                const int gap = 10;
                const int height = 40;
                const int rightEdge = 14;
                const int leftLimit = 14;
                int right = ClientSize.Width - rightEdge;
                int bottom = 310;
                int rows = 1;
                var widths = new int[choices.Length];
                for (int i = 0; i < choices.Length; i++) widths[i] = ChoiceButtonWidth(choices[i]);
                var layout = new List<(int Index, Rectangle Bounds)>();
                for (int i = choices.Length - 1; i >= 0; i--)
                {
                    int w = widths[i];
                    if (right - w < leftLimit && right < ClientSize.Width - rightEdge)
                    {
                        rows++;
                        right = ClientSize.Width - rightEdge;
                        bottom -= height + gap;
                    }
                    int left = Math.Max(leftLimit, right - w);
                    layout.Add((i, new Rectangle(left, bottom, w, height)));
                    right = left - gap;
                }
                if (rows > 1)
                {
                    // 多行时把窗体向上长高，按钮整体下移，保持最右下方是保守项。
                    int extra = (rows - 1) * (height + gap);
                    ClientSize = new Size(ClientSize.Width, ClientSize.Height + extra);
                    for (int k = 0; k < layout.Count; k++)
                    {
                        var item = layout[k];
                        layout[k] = (item.Index, new Rectangle(item.Bounds.X, item.Bounds.Y + extra,
                            item.Bounds.Width, item.Bounds.Height));
                    }
                }
                foreach ((int i, Rectangle bounds) in layout)
                {
                    var button = new AntdUI.Button
                    {
                        Text = choices[i],
                        Size = bounds.Size,
                        Location = bounds.Location,
                        Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
                        Radius = UIThemeHelper.ControlRadius,
                    };
                    int index = i;
                    button.Click += (_, _) =>
                    {
                        ChosenIndex = index;
                        DialogResult = DialogResult.OK;
                        Close();
                    };
                    Controls.Add(button);
                    if (i == choices.Length - 1) _cancelButton = button;
                    if (i == 0) _dangerButton = button;
                }

                // 不设 AcceptButton（Enter 不选任何分支）；Esc 等价于"什么都不做"
                CancelButton = _cancelButton;
                UIThemeHelper.ApplyDpiScale(this);
                UIThemeHelper.Apply(this);
                if (danger)
                {
                    // 背景保持默认主题色；只把标题和危险操作按钮（如「仍然启动」）标红。
                    ThemePalette palette = ThemeManager.Palette;
                    _header.ForeColor = palette.DangerText;
                    if (_dangerButton != null) _dangerButton.ForeColor = palette.DangerText;
                }
            }

            protected override void OnShown(EventArgs e)
            {
                base.OnShown(e);
                // 不要默认全选：光标停在开头，焦点落在"什么都不做"那个按钮上
                _body.SelectionStart = 0;
                _body.SelectionLength = 0;
                if (_cancelButton != null) ActiveControl = _cancelButton;
            }
        }

        /// <summary>FD-156：分支按钮宽度按文本实测（下限 132；上限 560 防极端长串），避免固定宽度裁掉长本地化文案。</summary>
        internal static int ChoiceButtonWidth(string text)
        {
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            Size measured = TextRenderer.MeasureText(text ?? string.Empty, UIThemeHelper.UiFont(11f),
                new Size(int.MaxValue, int.MaxValue), flags);
            return Math.Max(132, Math.Min(560, measured.Width + 36));
        }

        #endregion

        #region 正文拼装

        /// <summary>
        /// 拼正文：各段之间空一行。段内换行由调用方负责（明细行直接每行一条）。
        /// </summary>
        public static string Body(params string[] blocks) =>
            string.Join(Environment.NewLine + Environment.NewLine, blocks);

        /// <summary>
        /// 明细行：<c>磁盘 0（脱机，型号，111.8 GiB）：原因</c>。
        /// 盘名由 <see cref="DiskText"/> 统一生成，本方法只负责拼分隔符与原因。
        /// </summary>
        public static string DiskLine(string disk, string reason) =>
            Locale.T("dialog.diskLine", disk, reason);

        #endregion
    }
}
