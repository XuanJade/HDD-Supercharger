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
using System.Linq;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    // FD-038：ModeManage.Run（设置页重复的模式弹窗入口）已删除；模式统一由左导航「模式选择」页维护。

    internal sealed class ModeManageForm : ThemedForm, ILocalizable
    {
        private const int RowHeight = 54;

        /// <summary>行最小宽度：列布局见 <see cref="BuildRow"/>（三档下拉比原来的两档宽）</summary>
        private const int RowWidthMin = 800;

        /// <summary>
        /// 三档下拉的显示顺序（2026-12-25 用户要求）：安全 → 高速 → 极限。
        /// 不能把 ModeTier 的数值直接当 SelectedIndex：枚举值服务于内部旧配置语义，不是展示顺序。
        /// </summary>
        private static readonly ModeTier[] TierDisplayOrder =
        {
            ModeTier.Safe, ModeTier.SpeedProtected, ModeTier.Speed
        };

        private readonly DiskConfig _config;
        private readonly List<ModeRow> _modeRows = new();
        private readonly List<PhysicalDiskInfo> _disks = new();
        private readonly Panel _header = new();
        private readonly Panel _rowsPanel = new();
        private readonly FlowLayoutPanel _rowsFlow = new();
        private readonly AntdUI.Label _banner = new();
        private readonly AntdUI.Label _hdrDisk = new();
        private readonly AntdUI.Label _hdrIdentity = new();
        private readonly AntdUI.Label _hdrMode = new();
        private readonly AntdUI.Label _hdrWindow = new();
        private readonly AntdUI.Label _hdrStatus = new();
        private readonly AntdUI.Button _allSafe = new();
        private readonly AntdUI.Button _allSpeed = new();
        private readonly AntdUI.Button _help = new();
        private readonly AntdUI.Button _extremeAdvanced = new();
        private readonly AntdUI.Button _cancel = new();
        private readonly AntdUI.Button _ok = new();
        private readonly ToolTip _tips = new();

        /// <summary>窗口 OK 后的结果（只含极限条目；安全/未配置不写配置）。</summary>
        public List<DiskModeConfig> Result { get; private set; } = new();

        public Dictionary<string, List<Control>> TextBindings { get; } = new();

        private sealed class ModeRow
        {
            public string Identity = string.Empty;
            /// <summary>已连接的盘保留枚举快照；语言切换时重算 DiskText（英文界面不能残留「磁盘 N」）。</summary>
            public PhysicalDiskInfo? DiskInfo;
            public string DiskText = string.Empty;
            public string IdentityText = string.Empty;
            public bool Connected;
            public bool HasL2;
            public DiskModeConfig? Existing;

            public AntdUI.Panel Container = new();
            public AntdUI.Label Disk = new();
            public AntdUI.Label IdentityLabel = new();
            /// <summary>三档下拉：安全 / 高速 / 极限（见 <see cref="TierDisplayOrder"/>）。</summary>
            public AntdUI.Select Tier = new();
            /// <summary>最近一次有效档位。试图选不能用的高速时回退到它（不改成极限）。</summary>
            public ModeTier ValidTier = ModeTier.Safe;
            public AntdUI.InputNumber Window = new();
            /// <summary>极限模式 RAM 写回脏上限（MiB）；0=自动，正数=自定义请求值。</summary>
            public int DirtyLimitMiB;
            /// <summary>极限模式 FLUSH/FUA 快速返回（只唤醒后台写回，不等排空）。</summary>
            public bool NoWaitFlush;
            public AntdUI.Label Status = new();
        }

        public ModeManageForm(DiskConfig config)
        {
            _config = config;

            // 行/按钮都是显式像素布局：按 DPI 缩放，不跟随字体行高。
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            MaximizeBox = true;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            // 860×580：嵌入「模式选择」页时刚好放进内容区（不再出现横向滚动条）
            ClientSize = new Size(860, 580);
            MinimumSize = new Size(800, 520);

            LoadDisks();
            BuildLayout();
            BuildRows();
            BuildButtons();
            UpdateExtremeAdvancedVisibility();
            BindStaticText();
            LocalizationManager.Apply(this);
            UIThemeHelper.ApplyDpiScale(this);
            UpdateBannerColor();
        }

        private void LoadDisks()
        {
            try
            {
                _disks.AddRange(PhysicalDiskHandle.Enumerate());
            }
            catch (Exception ex)
            {
                // 枚举失败（极少数非管理员/设备栈异常）时仍允许编辑已保存条目。
                LogService.DebugFile($"模式管理：枚举磁盘失败（仅显示已配置条目）：{ex.Message}");
            }

            _disks.Sort((a, b) => a.DiskNumber.CompareTo(b.DiskNumber));

            foreach (PhysicalDiskInfo disk in _disks)
            {
                string identity = PhysicalDiskHandle.DescribeIdentity(disk);
                if (identity.Length == 0) continue;
                DiskModeConfig? entry = DiskModeConfig.Find(_config.DiskModes, identity);
                _modeRows.Add(new ModeRow
                {
                    Identity = identity,
                    DiskInfo = disk,
                    DiskText = DiskText.Full(disk),
                    IdentityText = identity,
                    Connected = true,
                    HasL2 = HasUsableL2(identity),
                    Existing = entry,
                    DirtyLimitMiB = WriteBackDrainBudget.NormalizeDirtyLimitMiB(entry?.WriteBackDirtyLimitMiB ?? 0),
                    NoWaitFlush = entry?.ExtremeNoWaitFlush ?? ((entry?.WriteBackDirtyLimitMiB ?? 0) > 0),
                });
            }

            // 已配置但当前没接上的盘：保留行，允许先改模式，避免换盘后配置丢失。
            foreach (DiskModeConfig entry in _config.DiskModes)
            {
                if (entry == null || entry.DiskIdentity.Length == 0) continue;
                if (_modeRows.Exists(r => string.Equals(r.Identity, entry.DiskIdentity, StringComparison.Ordinal))) continue;

                _modeRows.Add(new ModeRow
                {
                    Identity = entry.DiskIdentity,
                    DiskText = Locale.T("mode.offline"),
                    IdentityText = entry.DiskIdentity,
                    Connected = false,
                    HasL2 = HasUsableL2(entry.DiskIdentity),
                    Existing = entry,
                    DirtyLimitMiB = WriteBackDrainBudget.NormalizeDirtyLimitMiB(entry.WriteBackDirtyLimitMiB),
                    NoWaitFlush = entry.ExtremeNoWaitFlush ?? (entry.WriteBackDirtyLimitMiB > 0),
                });
            }
        }

        private bool HasUsableL2(string identity)
        {
            L2DiskConfig? l2 = L2DiskConfig.Find(_config.L2Disks, identity);
            return l2 != null && l2.Enabled && !string.IsNullOrWhiteSpace(l2.CacheVolume) && l2.MaxBytes > 0;
        }

        private void BuildLayout()
        {
            _banner.Location = new Point(12, 10);
            _banner.Size = new Size(836, 44);
            _banner.AutoSize = false;
            _banner.TextMultiLine = true;
            _banner.TextAlign = ContentAlignment.MiddleLeft;
            _banner.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _banner.Tag = "ui:secondary";
            Controls.Add(_banner);

            _header.Location = new Point(12, 58);
            _header.Size = new Size(836, 24);
            _header.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            ConfigureHeader(_hdrDisk, 14, 160);
            ConfigureHeader(_hdrIdentity, 182, 125);
            ConfigureHeader(_hdrMode, 315, 180);
            ConfigureHeader(_hdrWindow, 503, 88);
            ConfigureHeader(_hdrStatus, 600, 200);
            _header.Controls.AddRange(new Control[]
            {
                _hdrDisk, _hdrIdentity, _hdrMode, _hdrWindow, _hdrStatus
            });
            Controls.Add(_header);

            _rowsPanel.Location = new Point(12, 84);
            _rowsPanel.Size = new Size(836, 418);
            _rowsPanel.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _rowsPanel.AutoScroll = true;
            _rowsPanel.ClientSizeChanged += (s, e) => ResizeRows();

            _rowsFlow.Location = new Point(0, 0);
            _rowsFlow.AutoSize = true;
            _rowsFlow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _rowsFlow.FlowDirection = FlowDirection.TopDown;
            _rowsFlow.WrapContents = false;
            _rowsPanel.Controls.Add(_rowsFlow);
            Controls.Add(_rowsPanel);
        }

        private static void ConfigureHeader(AntdUI.Label label, int x, int width)
        {
            label.Location = new Point(x, 2);
            label.Size = new Size(width, 22);
            label.AutoSize = false;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.Tag = "ui:secondary";
        }

        private void BuildRows()
        {
            foreach (ModeRow row in _modeRows)
            {
                BuildRow(row);
            }
            ResizeRows();
        }

        private void BuildRow(ModeRow row)
        {
            row.Container = new AntdUI.Panel
            {
                Height = RowHeight,
                Width = RowWidth,
                Margin = new Padding(0, 0, 0, 6),
                Radius = 10,
                BorderWidth = 1f,
                Tag = "ui:card",
            };

            row.Disk = new AntdUI.Label
            {
                Location = new Point(14, 16),
                Size = new Size(160, 24),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                Tag = "ui:card-title",
                Text = row.DiskText,
            };
            row.IdentityLabel = new AntdUI.Label
            {
                Location = new Point(182, 16),
                Size = new Size(125, 24),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                Tag = "ui:secondary",
                Text = row.IdentityText,
            };
            // 三选一档位（需求 7）：把原来「模式 + 掉电保护勾选框」两个正交控件合成一个下拉
            row.Tier = new AntdUI.Select
            {
                Location = new Point(315, 12),
                Size = new Size(180, 32),
                Radius = 8,
            };
            FillTierItems(row.Tier, row.HasL2);
            ModeTier currentTier = row.Existing?.ResolveTier() ?? ModeTier.Safe;
            // 旧配置可能是「高速 + 之后 L2 被停用」：沿用既有规则按极限打开，但不把选择改成别的档。
            if (currentTier == ModeTier.SpeedProtected && !row.HasL2) currentTier = ModeTier.Speed;
            row.ValidTier = currentTier;
            row.Tier.SelectedIndex = DisplayIndexOf(currentTier);

            row.Window = new AntdUI.InputNumber
            {
                Location = new Point(503, 12),
                Size = new Size(88, 32),
                Minimum = CachePolicy.MinDeferredWindowMs,
                Maximum = CachePolicy.MaxDeferredWindowMs,
                Increment = 100,
                Value = Math.Clamp(row.Existing?.DeferredWindowMs ?? DiskModeConfig.DefaultDeferredWindowMs,
                    CachePolicy.MinDeferredWindowMs, CachePolicy.MaxDeferredWindowMs),
            };
            row.Status = new AntdUI.Label
            {
                Location = new Point(600, 5),
                Size = new Size(200, 44),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = false,
                TextMultiLine = true,
                Tag = "ui:secondary",
            };

            ApplyRowState(row);
            row.Tier.SelectedIndexChanged += (s, e) => OnTierSelectionChanged(row);

            row.Container.Controls.AddRange(new Control[]
            {
                row.Disk, row.IdentityLabel, row.Tier, row.Window, row.Status
            });
            _tips.SetToolTip(row.Disk, row.DiskText);
            _tips.SetToolTip(row.IdentityLabel, row.IdentityText);
            _tips.SetToolTip(row.Tier, TierTooltip(row));
            _tips.SetToolTip(row.Window, Locale.T("mode.col.window"));
            _rowsFlow.Controls.Add(row.Container);
        }

        private void ApplyRowState(ModeRow row)
        {
            ModeTier tier = TierAtDisplayIndex(row.Tier.SelectedIndex);

            row.Window.Enabled = tier != ModeTier.Safe;

            ThemePalette p = ThemeManager.Palette;
            // 极限模式（无掉电保护、无写回日志）用红字显著区分；高速/安全用正文色。
            row.Tier.ForeColor = tier == ModeTier.Speed ? p.DangerText : p.TextPrimary;
            if (tier == ModeTier.Safe)
            {
                row.Status.Text = Locale.T("mode.note.safe");
                row.Status.ForeColor = p.TextSecondary;
            }
            else if (!row.Connected)
            {
                row.Status.Text = Locale.T("mode.note.offline");
                row.Status.ForeColor = p.WarningText;
            }
            else if (!row.HasL2)
            {
                row.Status.Text = Locale.T("mode.note.noL2");
                row.Status.ForeColor = p.DangerText;
            }
            else if (tier == ModeTier.SpeedProtected)
            {
                row.Status.Text = Locale.T("mode.note.speedProtected");
                row.Status.ForeColor = p.Accent;
            }
            else
            {
                row.Status.Text = Locale.T("mode.note.speed");
                row.Status.ForeColor = p.DangerText;
            }
            _tips.SetToolTip(row.Status, row.Status.Text);
            UpdateExtremeAdvancedVisibility();
        }

        /// <summary>
        /// 下拉选项变更：没有可用 L2 的盘不能选高速（选项已置灰并带原因）。
        /// 键盘/程序化仍可能把索引改到该项——恢复上一个有效档位，绝不偷换成极限模式。
        /// </summary>
        private void OnTierSelectionChanged(ModeRow row)
        {
            if (_restoringTierSelection) return;
            ModeTier requested = TierAtDisplayIndex(row.Tier.SelectedIndex);
            if (requested == ModeTier.SpeedProtected && !row.HasL2)
            {
                _restoringTierSelection = true;
                try
                {
                    row.Tier.SelectedIndex = DisplayIndexOf(row.ValidTier);
                }
                finally
                {
                    _restoringTierSelection = false;
                }
                ApplyRowState(row);
                return;
            }
            row.ValidTier = requested;
            ApplyRowState(row);
        }

        private bool _restoringTierSelection;

        /// <summary>只要有任意一行选中极限模式，就在底部「模式说明…」旁显示「极限模式高级设置…」。</summary>
        private void UpdateExtremeAdvancedVisibility()
        {
            bool anyExtreme = false;
            foreach (ModeRow row in _modeRows)
            {
                if (TierAtDisplayIndex(row.Tier.SelectedIndex) == ModeTier.Speed) { anyExtreme = true; break; }
            }
            _extremeAdvanced.Visible = anyExtreme;
        }

        /// <summary>三档下拉的选项（语言切换后要重建）</summary>
        private static void FillTierItems(AntdUI.Select combo, bool hasL2)
        {
            combo.Items.Clear();
            foreach (ModeTier tier in TierDisplayOrder)
            {
                bool blocked = tier == ModeTier.SpeedProtected && !hasL2;
                // 原因必须写进主 Text；AntdUI 2.4.22 的 SelectItem.SubText 会和主标题画在同一位置，
                // 125% DPI 下两者重叠不可读，所以不要再用 SubText。文字保持一行、足够短放进 180px 下拉。
                string text = Locale.T(blocked ? "mode.tier.speedProtectedNeedsL2" : TierLocaleKey(tier));
                var item = new AntdUI.SelectItem(text, null!)
                {
                    Enable = !blocked,
                };
                // 仍由 Enable=false 让该项保持禁选；主题色只作提示色设定，实际禁用绘制以 AntdUI 为准。
                if (blocked) item.Fore = ThemeManager.Palette.WarningText;
                combo.Items.Add(item);
            }
            // AntdUI.Select 重建 Items 后须先清空再重选，否则界面上仍显示旧语言的已选文本。
            combo.SelectedIndex = -1;
        }

        private static string TierTooltip(ModeRow row)
        {
            string help = Locale.T("mode.tier.help");
            return row.HasL2 ? help : help + Environment.NewLine + Locale.T("mode.tier.protectedNeedsL2");
        }

        private static string TierLocaleKey(ModeTier tier) => tier switch
        {
            ModeTier.SpeedProtected => "mode.tier.speedProtected",
            ModeTier.Speed => "mode.tier.speed",
            _ => "mode.tier.safe",
        };

        private static int DisplayIndexOf(ModeTier tier)
            => Math.Max(0, Array.IndexOf(TierDisplayOrder, tier));

        private static ModeTier TierAtDisplayIndex(int index)
            => index >= 0 && index < TierDisplayOrder.Length ? TierDisplayOrder[index] : ModeTier.Safe;

        private int RowWidth => Math.Max(RowWidthMin, _rowsPanel.ClientSize.Width - 4);

        private void ResizeRows()
        {
            int width = RowWidth;
            foreach (ModeRow row in _modeRows)
            {
                row.Container.Width = width;
                // 状态列吃到行尾。起点必须取缩放后的真实 Left，不能再用 660 这类设计坐标去减实际像素宽：
                // 125% 缩放下那样会算出比真实剩余宽度大一截的 Width，文字显示在容器外被裁。
                row.Status.Width = Math.Max(0, width - row.Status.Left);
                _hdrStatus.Width = Math.Max(0, width - _hdrStatus.Left);
            }
        }

        private BlockGeometry RowGeometry(ModeRow row)
        {
            int bytesPerSector = row.DiskInfo?.BytesPerSector ?? 512;
            long sizeBytes = row.DiskInfo?.SizeBytes ?? 0;
            return BlockGeometry.ForDisk(_config, row.Identity, bytesPerSector, sizeBytes);
        }

        /// <summary>与运行时同一套预算函数：算出本行自动/实际生效脏上限和保守排空估算。</summary>
        private (long Effective, long Auto, double Seconds) ResolveRowDirtyPlan(ModeRow row, int requestedMiB)
        {
            BlockGeometry geometry = RowGeometry(row);
            int drainMs = Math.Clamp(_config.DrainTimeoutMs <= 0 ? 60000 : _config.DrainTimeoutMs, 100, 3600000);
            int iops = WriteBackDrainBudget.NormalizeIops(_config.WriteBackDrainBudgetIops);
            long auto = WriteBackDrainBudget.ComputeCapForThisMachine(geometry.BlockSize, drainMs, iops, 0);
            long effective = WriteBackDrainBudget.ComputeCapForThisMachine(geometry.BlockSize, drainMs, iops,
                WriteBackDrainBudget.NormalizeDirtyLimitMiB(requestedMiB));
            double seconds = WriteBackDrainBudget.EstimateDrainSecondsForBytes(effective, geometry.BlockSize, iops);
            return (effective, auto, seconds);
        }

        private void EditDirtyLimit(ModeRow row)
        {
            ModeTier tier = TierAtDisplayIndex(row.Tier.SelectedIndex);
            if (tier != ModeTier.Speed) return;
            using var dialog = new WriteBackLimitForm(
                _config, row.DiskText, row.Identity,
                row.DiskInfo?.BytesPerSector ?? 512, row.DiskInfo?.SizeBytes ?? 0,
                row.DirtyLimitMiB, row.NoWaitFlush);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            row.DirtyLimitMiB = dialog.SelectedMiB;
            row.NoWaitFlush = dialog.SelectedNoWaitFlush;
            ApplyRowState(row);
        }

        /// <summary>「极限模式高级设置…」：始终只列当前选中极限模式的盘；多盘时先选一块。</summary>
        private void OpenExtremeAdvanced()
        {
            var extremes = new List<ModeRow>();
            foreach (ModeRow row in _modeRows)
            {
                if (TierAtDisplayIndex(row.Tier.SelectedIndex) == ModeTier.Speed) extremes.Add(row);
            }
            if (extremes.Count == 0) return;
            if (extremes.Count == 1) { EditDirtyLimit(extremes[0]); return; }

            var options = new List<string>();
            foreach (ModeRow row in extremes)
            {
                (long effective, _, double seconds) = ResolveRowDirtyPlan(row, row.DirtyLimitMiB);
                string cap = row.DirtyLimitMiB == 0
                    ? Locale.T("mode.dirty.autoShort", ServiceConstants.FormatCapacity(effective))
                    : ServiceConstants.FormatCapacity(effective);
                string flush = row.NoWaitFlush ? Locale.T("mode.dirty.confirm.noWaitTag") : string.Empty;
                options.Add(Locale.T("mode.dirty.chooseItem", row.DiskText, cap,
                    WriteBackLimitForm.FormatDrainSeconds(seconds), flush));
            }
            options.Add(Locale.T("dialog.cancel"));
            int chosen = Dialogs.Choose(this, Locale.T("mode.dirty.chooseTitle"),
                Locale.T("mode.dirty.chooseBody"), options.ToArray());
            if (chosen >= 0 && chosen < extremes.Count) EditDirtyLimit(extremes[chosen]);
        }

        /// <summary>
        /// 保存前只对极限模式的风险设置做一次危险确认：任一盘自定义值高于自动值，或启用了 FLUSH/FUA 快速返回。
        /// 取消则不保存、不退出编辑窗；高速/安全不参与。
        /// </summary>
        private bool ConfirmRiskyDirtyLimits()
        {
            var items = new List<string>();
            foreach (ModeRow row in _modeRows)
            {
                if (TierAtDisplayIndex(row.Tier.SelectedIndex) != ModeTier.Speed) continue;
                (long effective, long autoCap, double seconds) = ResolveRowDirtyPlan(row, row.DirtyLimitMiB);
                bool aboveAuto = effective > autoCap;
                if (!aboveAuto && !row.NoWaitFlush) continue;
                string tag = row.NoWaitFlush ? Locale.T("mode.dirty.confirm.noWaitTag") : string.Empty;
                items.Add(Locale.T("mode.dirty.confirm.item", row.DiskText,
                    ServiceConstants.FormatCapacity(effective), ServiceConstants.FormatCapacity(autoCap),
                    WriteBackLimitForm.FormatDrainSeconds(seconds), tag));
            }
            if (items.Count == 0) return true;
            return Dialogs.ConfirmDanger(this, Locale.T("mode.dirty.confirm.title"),
                Locale.T("mode.dirty.confirm.body", string.Join(Environment.NewLine, items)),
                Locale.T("mode.dirty.confirm.ok"));
        }

        private void BuildButtons()
        {
            void Place(AntdUI.Button button, int x, int width)
            {
                button.Location = new Point(x, 512);
                button.Size = new Size(width, 36);
                button.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
                Controls.Add(button);
            }

            Place(_allSafe, 12, 110);
            Place(_allSpeed, 130, 110);
            Place(_help, 248, 120);
            Place(_extremeAdvanced, 376, 230);
            _extremeAdvanced.Visible = false;

            _cancel.Location = new Point(630, 512);
            _cancel.Size = new Size(100, 36);
            _cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            Controls.Add(_cancel);

            _ok.Location = new Point(740, 512);
            _ok.Size = new Size(108, 36);
            _ok.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _ok.Type = AntdUI.TTypeMini.Primary;
            Controls.Add(_ok);

            _allSafe.Click += (s, e) => SetAllTier(ModeTier.Safe);
            _allSpeed.Click += (s, e) => SetAllTier(ModeTier.Speed);
            _extremeAdvanced.Click += (s, e) => OpenExtremeAdvanced();
            _help.Click += (s, e) =>
            {
                if (!HelpDocument.Open())
                {
                    Dialogs.Fail(this, Locale.T("dialog.fail.openDocs"),
                        Locale.T("settings.msg.docsOpenFailed", HelpDocument.FilePath));
                }
            };
            _cancel.DialogResult = DialogResult.Cancel;
            _ok.Click += (s, e) =>
            {
                // FD-131：清空输入框等极端输入不得让 Click 处理器抛异常（异常会走 ThreadException 崩溃框）。
                try
                {
                    List<DiskModeConfig> candidate = BuildResult();
                    if (!ConfirmRiskyDirtyLimits()) return;
                    Result = candidate;
                }
                catch (Exception ex)
                {
                    Dialogs.Fail(this, Locale.T("dialog.fail.modeSave"), ex.Message);
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            CancelButton = _cancel;
            AcceptButton = _ok;
        }

        private void SetAllTier(ModeTier tier)
        {
            foreach (ModeRow row in _modeRows)
            {
                // 「高速模式」只对启用 L2 的盘可选，其余保持「极限模式」
                row.Tier.SelectedIndex = DisplayIndexOf(DiskModeConfig.RequiresL2(tier) && !row.HasL2 ? ModeTier.Speed : tier);
            }
        }

        /// <summary>
        /// FD-131：InputNumber.Value 在本版 AntdUI 是非空 decimal（清空文本保持旧值），
        /// 仍统一夹到 [MinDeferredWindowMs, MaxDeferredWindowMs]；0/负/越界回退默认 2000 ms，绝不强转抛异常。
        /// </summary>
        internal static int NormalizeDeferredWindowMs(decimal value)
        {
            if (value <= 0m) return DiskModeConfig.DefaultDeferredWindowMs;
            if (value < CachePolicy.MinDeferredWindowMs) return CachePolicy.MinDeferredWindowMs;
            if (value > CachePolicy.MaxDeferredWindowMs) return CachePolicy.MaxDeferredWindowMs;
            return (int)value;
        }

        /// <summary>自定义脏上限输入归一：自定义档的正数夹到 [24, 2048] MiB；返回 0 只表示“自动”而不是本方法的结果。</summary>
        internal static int NormalizeDirtyLimitMiB(decimal value)
        {
            if (value <= 0m) return WriteBackDrainBudget.MinCustomDirtyLimitMiB;
            if (value < WriteBackDrainBudget.MinCustomDirtyLimitMiB) return WriteBackDrainBudget.MinCustomDirtyLimitMiB;
            if (value > WriteBackDrainBudget.MaxCustomDirtyLimitMiB) return WriteBackDrainBudget.MaxCustomDirtyLimitMiB;
            return (int)value;
        }

        private List<DiskModeConfig> BuildResult()
        {
            var result = new List<DiskModeConfig>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModeRow row in _modeRows)
            {
                ModeTier tier = TierAtDisplayIndex(row.Tier.SelectedIndex);
                if (tier == ModeTier.Safe) continue;   // 安全 = 不写条目（默认就是安全）
                if (!seen.Add(row.Identity)) continue;

                bool extreme = tier == ModeTier.Speed;
                var entry = new DiskModeConfig
                {
                    DiskIdentity = row.Identity,
                    DeferredWindowMs = NormalizeDeferredWindowMs(row.Window.Value),
                    // 只有极限模式可自定义脏上限与快速 FLUSH；高速模式一律自动、严格等待。
                    WriteBackDirtyLimitMiB = extreme ? WriteBackDrainBudget.NormalizeDirtyLimitMiB(row.DirtyLimitMiB) : 0,
                    ExtremeNoWaitFlush = extreme ? row.NoWaitFlush : false,
                    PreheatEnabled = row.Existing?.PreheatEnabled ?? true,
                };
                // 没有 L2 的盘不允许写「高速模式」（下拉项已置灰，OnTierSelectionChanged 也会回退，这里再兜一次）
                entry.ApplyTier(tier == ModeTier.SpeedProtected && row.HasL2 ? ModeTier.SpeedProtected : ModeTier.Speed);
                result.Add(entry);
            }
            return result;
        }

        private void BindStaticText()
        {
            Bind("mode.title", this);
            Bind("mode.banner.speedReadOnly", _banner);
            Bind("mode.col.disk", _hdrDisk);
            Bind("mode.col.identity", _hdrIdentity);
            Bind("mode.col.mode", _hdrMode);
            Bind("mode.col.window", _hdrWindow);
            Bind("mode.col.status", _hdrStatus);
            Bind("mode.allSafe", _allSafe);
            Bind("mode.allSpeed", _allSpeed);
            Bind("mode.help", _help);
            Bind("mode.extremeAdvanced", _extremeAdvanced);
            Bind("mode.cancel", _cancel);
            Bind("mode.ok", _ok);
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

        public void ApplyDynamicText()
        {
            Text = Locale.T("mode.title");

            foreach (ModeRow row in _modeRows)
            {
                // 重建下拉 Items 会把 SelectedIndex 清到 -1；期间不能让 Changed 事件把有效档位当作“安全”。
                _restoringTierSelection = true;
                try
                {
                    FillTierItems(row.Tier, row.HasL2);
                    row.Tier.SelectedIndex = DisplayIndexOf(row.ValidTier);
                }
                finally
                {
                    _restoringTierSelection = false;
                }
                // DiskText 里含「磁盘 / 脱机」等本地化文案，是建行时算好的；切语言必须重算并回写控件。
                row.DiskText = row.DiskInfo != null ? DiskText.Full(row.DiskInfo) : Locale.T("mode.offline");
                row.Disk.Text = row.DiskText;
                _tips.SetToolTip(row.Disk, row.DiskText);
                _tips.SetToolTip(row.Tier, TierTooltip(row));
                _tips.SetToolTip(row.Window, Locale.T("mode.col.window"));
                ApplyRowState(row);
            }
            UpdateExtremeAdvancedVisibility();
        }

        private void UpdateBannerColor()
        {
            _banner.ForeColor = ThemeManager.Palette.WarningText;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // AntdUI 美化：统一给标题/行/按钮上色（原生主题层不碰 AntdUI 控件，见 ThemeManager）。
            UIThemeHelper.Apply(this);
            foreach (ModeRow row in _modeRows) ApplyRowState(row);
            UpdateBannerColor();
        }
    }
}
