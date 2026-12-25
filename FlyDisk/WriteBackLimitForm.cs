// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
// This file is part of FlyDisk (GPL-3.0-or-later).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 每盘 RAM 写回脏上限的高级设置：自动（FD-015 预算）或自定义 MiB。
    /// 只编辑一个场景内的候选值；风险确认在模式管理真正保存时进行，当前运行会话不热改。
    /// </summary>
    internal sealed class WriteBackLimitForm : ThemedForm, ILocalizable
    {
        private readonly DiskConfig _config;
        private readonly string _diskLabel;
        private readonly string _identity;
        private readonly bool _journalEnabled;
        private readonly int _blockSize;
        private readonly int _drainMs;
        private readonly int _iops;
        private readonly int _initialMiB;
        private readonly long _autoCapBytes;
        private readonly long _hardCapBytes;

        private readonly AntdUI.Label _bannerLabel = new();
        private readonly AntdUI.Label _diskInfoLabel = new();
        private readonly AntdUI.Label _limitLabel = new();
        private readonly AntdUI.Label _unitLabel = new();
        private readonly AntdUI.Label _presetHint = new();
        private readonly AntdUI.Select _mode = new();
        private readonly AntdUI.InputNumber _limit = new();
        private readonly AntdUI.Button[] _presets = new AntdUI.Button[5];
        private readonly AntdUI.Label _effectiveLabel = new();
        private readonly AntdUI.Label _estimateLabel = new();
        private readonly AntdUI.Label _riskLabel = new();
        private readonly AntdUI.Label _adviceLabel = new();
        private readonly AntdUI.Button _cancel = new();
        private readonly AntdUI.Button _ok = new();
        private readonly ToolTip _tips = new();
        public Dictionary<string, List<Control>> TextBindings { get; } = new();

        private static readonly int[] PresetMiB = { 128, 256, 512, 1024, 2048 };

        /// <summary>对话框确认结果：0=自动；否则为规范化后的自定义 MiB。</summary>
        public int SelectedMiB { get; private set; }

        public WriteBackLimitForm(DiskConfig config, string diskLabel, string identity,
            int bytesPerSector, long sizeBytes, bool journalEnabled, int currentMiB)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _diskLabel = string.IsNullOrWhiteSpace(diskLabel) ? "—" : diskLabel;
            _identity = identity ?? string.Empty;
            _journalEnabled = journalEnabled;
            _initialMiB = WriteBackDrainBudget.NormalizeDirtyLimitMiB(currentMiB);
            SelectedMiB = _initialMiB;

            if (bytesPerSector <= 0 || bytesPerSector > BlockGeometry.MaxBlockBytes) bytesPerSector = 512;
            BlockGeometry geometry = BlockGeometry.ForDisk(config, identity, bytesPerSector, Math.Max(0, sizeBytes));
            _blockSize = geometry.BlockSize;
            _drainMs = Math.Clamp(config.DrainTimeoutMs <= 0 ? 60000 : config.DrainTimeoutMs, 100, 3600000);
            _iops = WriteBackDrainBudget.NormalizeIops(config.WriteBackDrainBudgetIops);
            _autoCapBytes = WriteBackDrainBudget.ComputeCapForThisMachine(_blockSize, _drainMs, _iops, 0);
            _hardCapBytes = WriteBackDrainBudget.HardCapForThisMachine();

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(660, 600);
            Text = Locale.T("mode.dirty.title");

            BuildLayout();
            BindStaticText();
            LocalizationManager.Apply(this);
            UIThemeHelper.ApplyDpiScale(this);
            ApplyInitialSelection();
            UpdatePreview();
        }

        private static void StyleLabel(AntdUI.Label label, int x, int y, int width, int height, bool multiline = false)
        {
            label.Location = new Point(x, y);
            label.Size = new Size(width, height);
            label.AutoSize = false;
            label.AutoEllipsis = !multiline;
            label.TextAlign = multiline ? ContentAlignment.TopLeft : ContentAlignment.MiddleLeft;
            label.TextMultiLine = multiline;
            label.Tag = "ui:secondary";
        }

        private void BuildLayout()
        {
            StyleLabel(_bannerLabel, 16, 14, 628, 58, multiline: true);
            StyleLabel(_diskInfoLabel, 16, 78, 628, 26);
            StyleLabel(_limitLabel, 16, 114, 112, 28);
            StyleLabel(_unitLabel, 442, 114, 48, 28);
            StyleLabel(_presetHint, 16, 158, 92, 30);
            StyleLabel(_effectiveLabel, 16, 204, 628, 28);
            StyleLabel(_estimateLabel, 16, 234, 628, 28);
            StyleLabel(_riskLabel, 16, 272, 628, 108, multiline: true);
            StyleLabel(_adviceLabel, 16, 386, 628, 74, multiline: true);

            _mode.Location = new Point(132, 108);
            _mode.Size = new Size(184, 36);
            _mode.Radius = 8;
            _mode.SelectedIndexChanged += (s, e) => { UpdateInputEnabled(); UpdatePreview(); };

            _limit.Location = new Point(324, 108);
            _limit.Size = new Size(112, 36);
            _limit.Minimum = WriteBackDrainBudget.MinCustomDirtyLimitMiB;
            _limit.Maximum = WriteBackDrainBudget.MaxCustomDirtyLimitMiB;
            _limit.Increment = 64;
            _limit.Value = _initialMiB > 0 ? _initialMiB : WriteBackDrainBudget.MinCustomDirtyLimitMiB;
            _limit.ValueChanged += (s, e) => UpdatePreview();

            for (int i = 0; i < PresetMiB.Length; i++)
            {
                int value = PresetMiB[i];
                var button = new AntdUI.Button
                {
                    Location = new Point(110 + i * 72, 154),
                    Size = new Size(64, 32),
                    Radius = 8,
                    Text = value.ToString(),
                };
                button.Click += (s, e) =>
                {
                    _mode.SelectedIndex = 1;
                    _limit.Value = value;
                    UpdateInputEnabled();
                    UpdatePreview();
                };
                _presets[i] = button;
            }

            _cancel.Location = new Point(420, 542);
            _cancel.Size = new Size(102, 36);
            _cancel.DialogResult = DialogResult.Cancel;
            _ok.Location = new Point(532, 542);
            _ok.Size = new Size(112, 36);
            _ok.Type = AntdUI.TTypeMini.Primary;
            _ok.Click += (s, e) =>
            {
                try
                {
                    SelectedMiB = _mode.SelectedIndex == 1 ? ModeManageForm.NormalizeDirtyLimitMiB(_limit.Value) : 0;
                }
                catch (Exception ex)
                {
                    Dialogs.Fail(this, Locale.T("mode.dirty.title"), ex.Message);
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            CancelButton = _cancel;
            AcceptButton = _ok;

            Controls.AddRange(new Control[]
            {
                _bannerLabel, _diskInfoLabel, _limitLabel, _mode, _limit, _unitLabel,
                _presetHint, _effectiveLabel, _estimateLabel, _riskLabel, _adviceLabel, _cancel, _ok
            });
            Controls.AddRange(_presets);

            _tips.SetToolTip(_mode, Locale.T("mode.dirty.modeTip"));
            _tips.SetToolTip(_limit, Locale.T("mode.dirty.limitTip"));
            _tips.SetToolTip(_riskLabel, Locale.T("mode.dirty.advice"));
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

        private void BindStaticText()
        {
            Bind("mode.dirty.banner", _bannerLabel);
            Bind("mode.dirty.limitLabel", _limitLabel);
            Bind("mode.dirty.unit", _unitLabel);
            Bind("mode.dirty.presetHint", _presetHint);
            Bind("mode.dirty.advice", _adviceLabel);
            Bind("mode.cancel", _cancel);
            Bind("mode.ok", _ok);
        }

        private void ApplyInitialSelection()
        {
            _mode.SelectedIndex = _initialMiB > 0 ? 1 : 0;
            UpdateInputEnabled();
            UpdatePreview();
        }

        private void UpdateInputEnabled()
        {
            bool custom = _mode.SelectedIndex == 1;
            _limit.Enabled = custom;
            foreach (AntdUI.Button button in _presets) button.Enabled = custom;
        }

        /// <summary>按当前输入刷新“实际生效”、排空估算与风险提示；不提交任何配置。</summary>
        private void UpdatePreview()
        {
            int requested = _mode.SelectedIndex == 1 ? ModeManageForm.NormalizeDirtyLimitMiB(_limit.Value) : 0;
            long effective = WriteBackDrainBudget.ComputeCapForThisMachine(_blockSize, _drainMs, _iops, requested);
            double seconds = WriteBackDrainBudget.EstimateDrainSecondsForBytes(effective, _blockSize, _iops);
            bool aboveAuto = effective > _autoCapBytes;

            _effectiveLabel.Text = requested == 0
                ? Locale.T("mode.dirty.effectiveAuto", ServiceConstants.FormatCapacity(effective), ServiceConstants.FormatCapacity(_hardCapBytes))
                : Locale.T("mode.dirty.effectiveCustom", requested + " MiB", ServiceConstants.FormatCapacity(effective), ServiceConstants.FormatCapacity(_hardCapBytes));
            _estimateLabel.Text = Locale.T("mode.dirty.estimate", FormatDrainSeconds(seconds));

            if (requested == 0)
            {
                _riskLabel.Text = Locale.T("mode.dirty.autoAdvice", ServiceConstants.FormatCapacity(effective));
                _riskLabel.ForeColor = ThemeManager.Palette.TextSecondary;
            }
            else if (!aboveAuto)
            {
                _riskLabel.Text = Locale.T("mode.dirty.infoLower", ServiceConstants.FormatCapacity(effective));
                _riskLabel.ForeColor = ThemeManager.Palette.TextSecondary;
            }
            else if (_journalEnabled)
            {
                _riskLabel.Text = Locale.T("mode.dirty.riskJournal", ServiceConstants.FormatCapacity(effective), FormatDrainSeconds(seconds));
                _riskLabel.ForeColor = ThemeManager.Palette.WarningText;
            }
            else
            {
                _riskLabel.Text = Locale.T("mode.dirty.riskNoJournal", ServiceConstants.FormatCapacity(effective), FormatDrainSeconds(seconds));
                _riskLabel.ForeColor = ThemeManager.Palette.WarningText;
            }
            _tips.SetToolTip(_riskLabel, _riskLabel.Text);
        }

        internal static string FormatDrainSeconds(double seconds)
        {
            if (seconds <= 0) return Locale.T("mode.dirty.drainZero");
            if (seconds < 60) return Locale.T("mode.dirty.seconds", seconds.ToString("0"));
            double minutes = seconds / 60.0;
            return Locale.T("mode.dirty.minutes", minutes >= 10 ? minutes.ToString("0") : minutes.ToString("0.#"));
        }

        public void ApplyDynamicText()
        {
            Text = Locale.T("mode.dirty.title");
            foreach (KeyValuePair<string, List<Control>> pair in TextBindings)
            {
                string text = Locale.T(pair.Key);
                foreach (Control control in pair.Value) control.Text = text;
            }
            _diskInfoLabel.Text = Locale.T("mode.dirty.diskInfo", _diskLabel, _identity);

            int selected = _mode.SelectedIndex;
            _mode.Items.Clear();
            _mode.Items.Add(Locale.T("mode.dirty.autoOption"));
            _mode.Items.Add(Locale.T("mode.dirty.customOption"));
            _mode.SelectedIndex = selected < 0 ? 0 : selected;
            _tips.SetToolTip(_mode, Locale.T("mode.dirty.modeTip"));
            _tips.SetToolTip(_limit, Locale.T("mode.dirty.limitTip"));
            UpdatePreview();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UIThemeHelper.Apply(this);
            UpdatePreview();
        }
    }
}
