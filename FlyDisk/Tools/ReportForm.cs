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
// 新增（2026-12-09，施工计划第 3 批）：生成详细报告窗口（需求 1 的快捷工具）。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 「生成详细报告」窗口（需求 1）：把版本 / 系统 / 磁盘 / 配置 / 会话 / 日志尾部汇总成一份文本，
    /// 供用户反馈问题时直接贴出来。**序列号只留后 4 位、路径只留盘符**（施工计划决策 7）。
    /// </summary>
    public sealed class ReportForm : AntdUI.Window, ILocalizable
    {
        /// <summary>日志尾部行数（够定位问题，又不至于让报告过长）</summary>
        private const int LogTailLines = 120;

        private readonly DiskConfig _config;
        private readonly Func<IReadOnlyList<CacheStats>> _snapshots;

        private readonly AntdUI.Input _body = new();
        private readonly AntdUI.Button _refresh = new();
        private readonly AntdUI.Button _copy = new();
        private readonly AntdUI.Button _save = new();
        private readonly AntdUI.Label _status = new();
        private readonly AntdUI.PageHeader _header = new();

        /// <summary>递增的报告生成代号：刷新防重入，只接受最新一次后台生成结果。</summary>
        private int _refreshVersion;

        /// <summary>报告正在后台生成（刷新/复制/保存暂时禁用，避免操作占位内容）。</summary>
        private bool _loading;

        private string _statusKey = string.Empty;
        private object?[] _statusArgs = Array.Empty<object?>();

        /// <summary>静态文本登记表（见 <see cref="ILocalizable"/>）</summary>
        public Dictionary<string, List<Control>> TextBindings { get; } = new();

        public ReportForm(DiskConfig config, Func<IReadOnlyList<CacheStats>> snapshots)
        {
            _config = config;
            _snapshots = snapshots;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(840, 650);
            MinimumSize = new Size(700, 580);
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = true;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            Text = Locale.T("report.title");
            Icon = AppIcon.Current;

            BuildLayout();
            BindStaticText();
            ThemeManager.Apply(this);
            UIThemeHelper.Apply(this);
            UIThemeHelper.ApplyDpiScale(this);
            RefreshReport();
        }

        private void BuildLayout()
        {
            _header.Dock = DockStyle.Top;
            _header.Height = 54;
            _header.Text = Locale.T("report.title");
            _header.ShowButton = true;
            _header.ShowIcon = true;
            _header.MaximizeBox = true;
            _header.MinimizeBox = false;
            _header.DragMove = true;
            try { _header.Icon = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响窗口 */ }

            var top = new Panel { Dock = DockStyle.Top, Height = 52, Padding = new Padding(12, 8, 12, 8) };

            _refresh.Dock = DockStyle.Left;
            _refresh.Width = 110;
            _refresh.Text = Locale.T("report.refresh");
            _refresh.Click += (s, e) => RefreshReport();

            _copy.Dock = DockStyle.Right;
            _copy.Width = 120;
            _copy.Text = Locale.T("report.copy");
            _copy.Click += (s, e) =>
            {
                if (_loading || string.IsNullOrEmpty(_body.Text)) return;
                try
                {
                    Clipboard.SetText(_body.Text);
                    SetStatus("report.copied");
                }
                catch (Exception ex)
                {
                    // 剪贴板被别的进程占用/拒绝时不能把异常抛到 UI 线程
                    SetStatus("report.failed", ex.Message);
                }
            };

            _save.Dock = DockStyle.Right;
            _save.Width = 120;
            _save.Text = Locale.T("report.save");
            _save.Click += (s, e) => SaveReport();

            top.Controls.Add(_refresh);
            top.Controls.Add(_save);
            top.Controls.Add(_copy);

            _body.Dock = DockStyle.Fill;
            _body.Multiline = true;
            _body.ReadOnly = true;
            _body.WordWrap = false;
            _body.AutoScroll = true;
            _body.Tag = "ui:log";

            _status.Dock = DockStyle.Bottom;
            _status.Height = 72;
            _status.AutoSize = false;
            _status.TextMultiLine = true;
            _status.TextAlign = ContentAlignment.TopLeft;
            _status.Padding = new Padding(6, 8, 6, 0);
            _status.Tag = "ui:secondary";

            Controls.Add(_body);
            Controls.Add(_status);
            Controls.Add(top);
            Controls.Add(_header);
        }

        private void BindStaticText()
        {
            Bind("report.title", this, _header);
            Bind("report.refresh", _refresh);
            Bind("report.copy", _copy);
            Bind("report.save", _save);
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

        /// <summary>语言切换后由 <see cref="LocalizationManager"/> 调用：静态文本由登记表刷新，这里重生成报告正文。</summary>
        public void ApplyDynamicText()
        {
            if (IsDisposed || Disposing) return;
            Text = Locale.T("report.title");
            _header.Text = Locale.T("report.title");
            RefreshReport();
        }

        private void SetStatus(string key, params object?[] args)
        {
            _statusKey = key;
            _statusArgs = args;
            _status.Text = Locale.T(key, args);
        }

        /// <summary>
        /// 后台生成报告：构造/刷新立即返回（先显示占位与状态），由 <see cref="Task.Run(Func{string})"/>
        /// 生成后回到 UI 线程设置 <c>_body</c>。UI 线程相关的数据（调用方快照、配置副本）先在 UI 线程取好，
        /// 后台线程不再回调 <c>_snapshots</c>（它可能访问主窗体会话列表）。
        /// </summary>
        private async void RefreshReport()
        {
            if (IsDisposed || Disposing) return;

            int version = ++_refreshVersion;
            _loading = true;
            try
            {
                _refresh.Enabled = false;
                _copy.Enabled = false;
                _save.Enabled = false;
                _body.Text = Locale.T("report.heading") + Environment.NewLine + Environment.NewLine +
                             Locale.T("page.loading");
                SetStatus("page.loading");

                // 有 UI 同步上下文时先让出：构造函数/按钮事件立即返回，不阻塞打开；
                // 随后仍在 UI 线程取快照与配置副本（_snapshots 会访问主窗体会话列表），再丢给后台。
                if (SynchronizationContext.Current != null)
                {
                    await Task.Yield();
                    if (version != _refreshVersion || IsDisposed || Disposing) return;
                }

                DiskConfig configSnapshot = SnapshotConfig();
                IReadOnlyList<CacheStats> snapshots = _snapshots() ?? Array.Empty<CacheStats>();
                string report = await Task.Run(() => BuildReport(configSnapshot, snapshots));

                if (version != _refreshVersion || IsDisposed || Disposing) return;
                _body.Text = report;
                SetStatus("report.ready", report.Length);
            }
            catch (Exception ex)
            {
                if (version != _refreshVersion || IsDisposed || Disposing) return;
                _body.Text = Locale.T("report.failed", ex.Message);
                SetStatus("report.failed", ex.Message);
            }
            finally
            {
                if (version == _refreshVersion && !IsDisposed && !Disposing)
                {
                    _loading = false;
                    _refresh.Enabled = true;
                    _copy.Enabled = true;
                    _save.Enabled = true;
                }
            }
        }

        /// <summary>复制一份配置快照给后台线程读：字符串/值字段用 Clone，列表逐项复制，避免 UI 线程同时改配置。</summary>
        private DiskConfig SnapshotConfig()
        {
            DiskConfig copy = _config.Clone();
            copy.DiskModes = _config.DiskModes.Select(entry => entry.Clone()).ToList();
            copy.L2Disks = _config.L2Disks.Select(entry => entry.Clone()).ToList();
            copy.RuntimeJournalVolumes = new List<string>(_config.RuntimeJournalVolumes);
            copy.RuntimeJournalCacheDirectories = new List<string>(_config.RuntimeJournalCacheDirectories);
            return copy;
        }

        /// <summary>生成报告正文</summary>
        private static string BuildReport(DiskConfig config, IReadOnlyList<CacheStats> snapshots)
        {
            var sb = new StringBuilder();

            sb.AppendLine(Locale.T("report.heading"));
            sb.AppendLine(Locale.T("report.generatedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
            sb.AppendLine(Locale.T("report.version", UpdateService.CurrentVersion));
            sb.AppendLine(Locale.T("report.runtime", Environment.Version.ToString(),
                Environment.Is64BitProcess ? "x64" : "x86", Environment.ProcessorCount));
            sb.AppendLine(Locale.T("report.os", Environment.OSVersion.VersionString));
            sb.AppendLine(Locale.T("report.configPath", ServiceConstants.ConfigFilePath));
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.cache"));
            sb.AppendLine(Locale.T("report.cache.memory", config.EnableMemoryCache,
                config.EvictionThreshold, config.StopCachingThreshold,
                config.L1MaxBytes == 0 ? Locale.T("report.cache.auto")
                    : config.L1MaxBytes < 0 ? Locale.T("report.cache.watermark") : config.L1MaxBytes.ToString()));
            sb.AppendLine(Locale.T("report.cache.preheat", config.EnablePreheat,
                config.PreheatDelaySeconds, config.PreheatRateMBps));
            sb.AppendLine(Locale.T("report.cache.iscsi", config.ListenAddress, config.ListenPort,
                config.EnableAutoIscsiLogin));
            sb.AppendLine(Locale.T("report.cache.ui", config.Language, config.ShowTrivia,
                config.AutoReonlineAfterStop));
            sb.AppendLine(Locale.T("report.cache.ledger", config.AllowRiskBypass));
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.l2"));
            if (config.L2Disks.Count == 0)
            {
                sb.AppendLine(Locale.T("report.none"));
            }
            else
            {
                foreach (L2DiskConfig entry in config.L2Disks)
                {
                    sb.AppendLine(Locale.T("report.l2Line", MaskIdentity(entry.DiskIdentity), entry.Enabled,
                        entry.CacheVolume, ServiceConstants.FormatBytes(entry.MaxBytes), entry.SectorsPerBlock));
                }
            }
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.modes"));
            if (config.DiskModes.Count == 0)
            {
                sb.AppendLine(Locale.T("report.none"));
            }
            else
            {
                foreach (DiskModeConfig entry in config.DiskModes)
                {
                    sb.AppendLine(Locale.T("report.modeLine", MaskIdentity(entry.DiskIdentity), entry.Mode,
                        entry.JournalEnabled, entry.DeferredWindowMs));
                }
            }
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.disks"));
            try
            {
                var disks = PhysicalDiskHandle.Enumerate().OrderBy(d => d.DiskNumber).ToList();
                if (disks.Count == 0) sb.AppendLine(Locale.T("report.none"));
                foreach (PhysicalDiskInfo disk in disks)
                {
                    string kind = !disk.SeekPenaltyKnown ? Locale.T("smart.kind.unknown")
                        : disk.IncursSeekPenalty ? Locale.T("smart.kind.hdd") : Locale.T("smart.kind.ssd");
                    sb.AppendLine(Locale.T("report.diskLine", disk.DiskNumber, disk.Model,
                        MaskSerial(disk.SerialNumber), disk.SizeText, disk.BusType, kind,
                        disk.IsOnline ? Locale.T("report.disk.online") : Locale.T("report.disk.offline")));
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine(Locale.T("report.failed", ex.Message));
            }
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.sessions"));
            if (snapshots.Count == 0)
            {
                sb.AppendLine(Locale.T("report.noneRunning"));
            }
            else
            {
                foreach (CacheStats stats in snapshots)
                {
                    long commands = stats.ReadCommandsTotal;
                    string hit = commands > 0
                        ? (stats.ReadFullHitCommandsTotal * 100.0 / commands).ToString("0.0") + "%"
                        : "—";
                    sb.AppendLine(Locale.T("report.sessionLine", stats.PhysicalDiskNumber, stats.DeviceModel,
                        stats.IsRunning, stats.Mode, stats.WriteStrategy, stats.JournalEnabled,
                        stats.TotalCacheSize / (1024 * 1024), stats.SsdCacheEnabled, hit,
                        stats.PendingWriteBlocks, stats.SourceGuardFaulted));
                }
            }
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.log", LogService.DebugLogFilePath));
            sb.AppendLine(new string('-', 78));
            sb.AppendLine(ReadLogTail());
            sb.AppendLine();
            sb.AppendLine(Locale.T("report.footer"));

            return sb.ToString();
        }

        /// <summary>读诊断日志尾部；文件不存在/读不了就明说，不抛</summary>
        private static string ReadLogTail()
        {
            try
            {
                string path = LogService.DebugLogFilePath;
                if (!File.Exists(path)) return Locale.T("report.logMissing");

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                long length = stream.Length;
                if (length <= 0) return string.Empty;

                // 只从尾部读：先向前找第 LogTailLines 个换行，再从行边界开始解码（不会截断 UTF-8 多字节字符）。
                long start = FindTailStart(stream, length, LogTailLines);
                long tailBytes = length - start;
                if (tailBytes <= 0) return string.Empty;
                if (tailBytes > int.MaxValue) start = length - int.MaxValue;

                byte[] buffer = new byte[(int)(length - start)];
                stream.Position = start;
                ReadExactly(stream, buffer, buffer.Length);

                string text = Encoding.UTF8.GetString(buffer);
                if (start == 0 && text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
                string[] lines = SplitLines(text);
                int take = Math.Min(LogTailLines, lines.Length);
                return string.Join(Environment.NewLine, lines, lines.Length - take, take);
            }
            catch (Exception ex)
            {
                return Locale.T("report.failed", ex.Message);
            }
        }

        /// <summary>
        /// 从文件尾向前找「最后 LogTailLines 行」的起始字节偏移。
        /// 末尾那个换行只是最后一行的终止符，不算额外空行（与 <see cref="File.ReadAllLines(string)"/> 口径一致）；
        /// 找到第 LogTailLines 个换行后返回它后一个字节（行边界）；不足则返回 0。
        /// </summary>
        private static long FindTailStart(FileStream stream, long length, int lineCount)
        {
            const int chunkSize = 16 * 1024;
            byte[] buffer = new byte[chunkSize];

            long scanEnd = length;
            if (scanEnd > 0)
            {
                stream.Position = scanEnd - 1;
                if (stream.ReadByte() == '\n') scanEnd--;
            }

            long position = scanEnd;
            int newlines = 0;
            while (position > 0)
            {
                int toRead = (int)Math.Min(chunkSize, position);
                long readStart = position - toRead;
                stream.Position = readStart;
                ReadExactly(stream, buffer, toRead);
                for (int i = toRead - 1; i >= 0; i--)
                {
                    if (buffer[i] != (byte)'\n') continue;
                    newlines++;
                    if (newlines == lineCount) return readStart + i + 1;
                }
                position = readStart;
            }
            return 0;
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) throw new EndOfStreamException();
                offset += read;
            }
        }

        /// <summary>按 \r\n / \n / \r 切行；文件末尾换行不产生额外空行（与 ReadAllLines 一致）。</summary>
        private static string[] SplitLines(string text)
        {
            var lines = new List<string>();
            if (text.Length == 0) return Array.Empty<string>();
            int lineStart = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch != '\r' && ch != '\n') continue;
                lines.Add(text.Substring(lineStart, i - lineStart));
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                lineStart = i + 1;
            }
            if (lineStart < text.Length) lines.Add(text.Substring(lineStart));
            return lines.ToArray();
        }

        /// <summary>身份串脱敏：型号|序列号 ⇒ 型号保留、序列号只留后 4 位</summary>
        public static string MaskIdentity(string identity)
        {
            int bar = identity.IndexOf('|');
            if (bar < 0) return MaskSerial(identity);
            return identity.Substring(0, bar + 1) + MaskSerial(identity.Substring(bar + 1));
        }

        /// <summary>序列号脱敏：长度 ≤4 时全遮，否则只留后 4 位</summary>
        public static string MaskSerial(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return "—";
            serial = serial.Trim();
            if (serial.Length <= 4) return new string('*', serial.Length);
            return new string('*', serial.Length - 4) + serial.Substring(serial.Length - 4);
        }

        private void SaveReport()
        {
            if (_loading) return;
            using var dialog = new SaveFileDialog
            {
                Title = Locale.T("report.save"),
                FileName = "FlyDisk-report-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".txt",
                Filter = Locale.T("report.filter"),
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;

            try
            {
                File.WriteAllText(dialog.FileName, _body.Text, new UTF8Encoding(false));
                SetStatus("report.saved", dialog.FileName);
            }
            catch (Exception ex)
            {
                SetStatus("report.failed", ex.Message);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _refreshVersion++;   // 作废在途生成，避免异步结果回到已释放的窗体
            base.Dispose(disposing);
        }
    }
}
