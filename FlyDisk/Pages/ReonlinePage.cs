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
//
// 新增（2026-12-09，施工计划第 3 批）：重联硬盘页（需求 2）。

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
    /// <summary>
    /// 「重联硬盘」页（需求 2）：**多选联机 + 全部联机 + 「停止加速后自动联机」开关**。
    ///
    /// 背景（不可忘记的设计口径）：用了 L2 的盘停止后**刻意保持脱机**——盘归本程序管，
    /// 跨重启的 L2 账本才敢直接采信。所以：
    /// - 默认仍然只有"未使用 L2 的盘"在停止后自动联机；
    /// - 打开「停止加速后自动联机」会**对所有盘**生效（含 L2 盘），并明确警告：
    ///   该盘下次加速时 L2 账本会被判不可信，需要先校验（或清空）。
    ///
    /// 联机动作复用 <see cref="TargetService.TryReonlineDisk"/>（未运行时会话用临时引擎兜底）。
    /// </summary>
    public sealed class ReonlinePage : UserControl
    {
        private readonly DiskConfig _config;
        private readonly Func<TargetService?> _engineProvider;
        private readonly Action _configChanged;
        private readonly Action<string> _log;

        private readonly Label _title = new();
        private readonly Label _hint = new();
        private readonly CheckedListBox _list = new();
        private readonly Button _refresh = new();
        private readonly Button _onlineSelected = new();
        private readonly Button _onlineAll = new();
        private readonly CheckBox _autoAfterStop = new();
        private readonly Label _autoWarning = new();
        private readonly TextBox _result = new();
        private readonly FlowLayoutPanel _buttons = new();

        /// <summary>脱机盘清单（与 <see cref="_list"/> 的下标一一对应）</summary>
        private List<PhysicalDiskInfo> _disks = new();

        /// <summary>会话全停后没有引擎可借时用的临时实例（首次联机时创建）</summary>
        private TargetService? _fallbackEngine;

        public ReonlinePage(DiskConfig config,
            Func<TargetService?> engineProvider,
            Action configChanged,
            Action<string> log)
        {
            _config = config;
            _engineProvider = engineProvider;
            _configChanged = configChanged;
            _log = log;

            Dock = DockStyle.Fill;
            Padding = new Padding(16, 12, 16, 12);

            BuildLayout();
            BindStaticText();
            RefreshDisks();
        }

        #region 布局

        private void BuildLayout()
        {
            // 列表（Fill 先加 ⇒ 最后铺满剩余空间）
            _list.Dock = DockStyle.Fill;
            _list.CheckOnClick = true;
            _list.IntegralHeight = false;
            _list.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Regular, GraphicsUnit.Point, 134);
            _list.Name = "reonlineList";

            // 底部：自动联机开关 + 警告 + 结果 + 按钮
            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 214, Name = "reonlineBottom" };
            _result.Dock = DockStyle.Fill;
            _result.Multiline = true;
            _result.ReadOnly = true;
            _result.ScrollBars = ScrollBars.Vertical;
            _result.Name = "reonlineResult";
            _result.BackColor = ThemeManager.IsDark ? Color.Black : Color.White;
            _result.ForeColor = ThemeManager.IsDark ? Color.White : Color.Black;

            _buttons.Dock = DockStyle.Bottom;
            _buttons.Height = 44;
            _buttons.FlowDirection = FlowDirection.LeftToRight;
            _buttons.WrapContents = false;
            _buttons.Name = "reonlineButtons";
            ConfigureButton(_refresh, 110);
            ConfigureButton(_onlineSelected, 150);
            ConfigureButton(_onlineAll, 130);
            _buttons.Controls.Add(_refresh);
            _buttons.Controls.Add(_onlineSelected);
            _buttons.Controls.Add(_onlineAll);
            _refresh.Click += (s, e) => RefreshDisks();
            _onlineSelected.Click += (s, e) => OnlineChecked();
            _onlineAll.Click += (s, e) => OnlineAll();

            var autoPanel = new Panel { Dock = DockStyle.Top, Height = 72, Name = "reonlineAuto" };
            _autoAfterStop.Dock = DockStyle.Top;
            _autoAfterStop.AutoSize = false;
            _autoAfterStop.Height = 28;
            _autoAfterStop.Name = "chkAutoAfterStop";
            _autoAfterStop.Checked = _config.AutoReonlineAfterStop;
            _autoAfterStop.CheckedChanged += (s, e) =>
            {
                _config.AutoReonlineAfterStop = _autoAfterStop.Checked;
                _configChanged();
                UpdateAutoWarning();
            };
            _autoWarning.Dock = DockStyle.Top;
            _autoWarning.AutoSize = false;
            _autoWarning.Height = 40;
            _autoWarning.ForeColor = Color.Gray;
            _autoWarning.Name = "lblAutoWarning";

            autoPanel.Controls.Add(_autoWarning);
            autoPanel.Controls.Add(_autoAfterStop);

            bottom.Controls.Add(_result);
            bottom.Controls.Add(_buttons);
            bottom.Controls.Add(autoPanel);

            Controls.Add(_list);
            Controls.Add(bottom);
            Controls.Add(_hint);
            Controls.Add(_title);
        }

        private static void ConfigureButton(Button button, int width)
        {
            button.AutoSize = false;
            button.Size = new Size(width, 32);
            button.Margin = new Padding(0, 6, 10, 0);
        }

        /// <summary>
        /// 页内静态文本。**页面不是 Form**，不在 <see cref="LocalizationManager"/> 的刷新范围里，
        /// 所以这里按当前语言直接取词；切换语言后由主窗体重建本页（见 Form1.ApplyDynamicText）。
        /// </summary>
        private void BindStaticText()
        {
            _title.Dock = DockStyle.Top;
            _title.AutoSize = false;
            _title.Height = 34;
            _title.Font = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold, GraphicsUnit.Point, 134);
            _title.Text = Locale.T("nav.reonline");

            _hint.Dock = DockStyle.Top;
            _hint.AutoSize = false;
            _hint.Height = 46;
            _hint.ForeColor = Color.Gray;
            _hint.Text = Locale.T("page.reonline.desc");

            _refresh.Text = Locale.T("reonline.refresh");
            _onlineSelected.Text = Locale.T("reonline.selected");
            _onlineAll.Text = Locale.T("reonline.all");
            _autoAfterStop.Text = Locale.T("reonline.autoAfterStop");

            Text = Locale.T("nav.reonline");
            UpdateAutoWarning();
        }

        #endregion

        /// <summary>「停止加速后自动联机」的影响提示：L2 盘会被标成红色警告</summary>
        private void UpdateAutoWarning()
        {
            bool hasL2 = _config.L2Disks.Any(entry => entry.Enabled);
            if (!_autoAfterStop.Checked)
            {
                _autoWarning.Text = Locale.T("reonline.autoOffHint");
                _autoWarning.ForeColor = Color.Gray;
                return;
            }

            _autoWarning.Text = hasL2 ? Locale.T("reonline.l2Warning") : Locale.T("reonline.autoOnHint");
            _autoWarning.ForeColor = hasL2 ? ThemeManager.Palette.DangerText : ThemeManager.Palette.TextSecondary;
        }

        /// <summary>重新枚举脱机盘（联机动作后盘会从清单里消失，所以每次动作完都刷一次）</summary>
        private void RefreshDisks()
        {
            _list.Items.Clear();
            _disks = new List<PhysicalDiskInfo>();
            try
            {
                foreach (PhysicalDiskInfo disk in PhysicalDiskHandle.Enumerate())
                {
                    if (disk.IsOnline) continue;   // 联机盘没什么可"重新联机"的
                    _disks.Add(disk);
                    _list.Items.Add(DescribeDisk(disk));
                }

                if (_disks.Count == 0)
                {
                    _result.Text = Locale.T("reonline.none");
                }
            }
            catch (Exception ex)
            {
                _result.Text = Locale.T("main.msg.enumerateFailed", ex.Message);
            }

            UpdateAutoWarning();
        }

        private static string DescribeDisk(PhysicalDiskInfo disk)
        {
            return "#" + disk.DiskNumber + "  " + disk.Model + "  " + disk.SizeText + "  " +
                   Locale.T("disk.offline");
        }

        private bool AnyChecked()
        {
            return _list.CheckedIndices.Count > 0;
        }

        private TargetService CurrentEngine()
        {
            TargetService? engine = _engineProvider();
            if (engine != null) return engine;
            return _fallbackEngine ??= new TargetService(_config);
        }

        private void OnlineChecked()
        {
            if (!AnyChecked())
            {
                _result.Text = Locale.T("reonline.pickFirst");
                return;
            }

            var picked = _list.CheckedIndices.Cast<int>().Select(index => _disks[index]).ToList();
            OnlineDisks(picked);
        }

        private void OnlineAll()
        {
            if (_disks.Count == 0)
            {
                _result.Text = Locale.T("reonline.none");
                return;
            }
            OnlineDisks(_disks.ToList());
        }

        private void OnlineDisks(IReadOnlyList<PhysicalDiskInfo> disks)
        {
            var lines = new List<string>();
            int ok = 0, failed = 0;

            foreach (PhysicalDiskInfo disk in disks)
            {
                try
                {
                    bool online = CurrentEngine().TryReonlineDisk(disk.DiskNumber, out string error);
                    if (online)
                    {
                        ok++;
                        string line = Locale.T("reonline.ok", disk.DiskNumber, disk.Model);
                        lines.Add(line);
                        _log(line);
                    }
                    else
                    {
                        failed++;
                        string line = Locale.T("reonline.failed", disk.DiskNumber, error);
                        lines.Add(line);
                        _log(line);
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    lines.Add(Locale.T("reonline.failed", disk.DiskNumber, ex.Message));
                }
            }

            lines.Add(Locale.T("reonline.summary", ok, failed));
            _result.Text = string.Join(Environment.NewLine, lines);

            // 联机成功的盘已不在脱机清单里，刷新一次让列表与事实一致
            RefreshDisks();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // TargetService 不是 IDisposable：它没启动过，直接放引用即可（没有句柄/线程要收）
                _fallbackEngine = null;
            }
            base.Dispose(disposing);
        }
    }
}
