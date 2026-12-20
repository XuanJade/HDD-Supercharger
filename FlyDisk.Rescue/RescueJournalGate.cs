// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Rescue 写回日志安全门：对 ScanCaches 找到的每个 wb.journal 调用与主程序共用的只读可信探针。
// 本文件只做分类与诊断，不修改任何日志、缓存或磁盘。

using System;
using System.Collections.Generic;
using System.Linq;
using FlyDisk.Engine;

namespace FlyDisk.Rescue
{
    internal sealed class RescueJournalGateItem
    {
        public RescueJournalInfo Journal { get; init; } = null!;
        public JournalTrustInfo Trust { get; init; } = null!;
        public bool Blocked { get; init; }
        public string Reason { get; init; } = string.Empty;
    }

    internal sealed class RescueJournalGateResult
    {
        public List<RescueJournalGateItem> Items { get; } = new();
        public List<string> Problems { get; } = new();
        public IEnumerable<RescueJournalGateItem> BlockedItems => Items.Where(i => i.Blocked);
        public int BlockedCount => Items.Count(i => i.Blocked);

        /// <summary>没有阻塞项即“所有发现的日志都是有效空头”；扫描错误或未知也一律算阻塞。</summary>
        public bool IsBlocked => BlockedCount > 0 || Problems.Count > 0;

        public string AuditText()
        {
            var parts = new List<string>();
            foreach (RescueJournalGateItem item in Items.Where(i => i.Blocked))
                parts.Add($"journal:{item.Journal.Path}|{item.Journal.Length}|{item.Reason}");
            foreach (string problem in Problems) parts.Add("scan:" + problem);
            return string.Join(" ; ", parts);
        }
    }

    internal static class RescueJournalGate
    {
        /// <summary>
        /// 与主程序 WriteBackJournal.Inspect.RequiresAttention 同源判据。
        /// 非空记录、损坏/截断/CRC 不符、非法日志头、扫描失败都阻塞；只有有效空头放行。
        /// </summary>
        public static RescueJournalGateResult Evaluate(RescueCacheScan scan)
        {
            var result = new RescueJournalGateResult();
            foreach (string warning in scan.Warnings)
                result.Problems.Add("扫描写回日志失败（状态未知，按阻塞处理）：" + warning);

            foreach (RescueJournalInfo journal in scan.Journals)
            {
                try
                {
                    JournalTrustInfo trust = JournalTrustProbe.Inspect(journal.Path);
                    bool blocked;
                    string reason;
                    if (!trust.Exists)
                    {
                        blocked = true;
                        reason = "扫描后日志不存在或无法打开（未知状态）";
                    }
                    else if (!trust.HeaderValid)
                    {
                        blocked = true;
                        reason = $"日志头损坏/未知格式（{trust.Error}；{trust.TailReason}）";
                    }
                    else if (trust.RequiresAttention)
                    {
                        blocked = true;
                        var parts = new List<string>();
                        if (trust.RecordCount > 0) parts.Add($"{trust.RecordCount} 条有效记录 / {trust.BlockCount} 块");
                        if (trust.TailCorrupt) parts.Add($"尾部损坏：{trust.TailReason}");
                        if (trust.Length > trust.HeaderSize) parts.Add($"文件 {trust.Length} B 超过 {trust.HeaderSize} B 文件头");
                        reason = parts.Count > 0 ? string.Join("；", parts) : "需要用户按 T6 处理的写回日志";
                    }
                    else
                    {
                        blocked = false;
                        reason = "有效空日志头（无待处理记录）";
                    }
                    result.Items.Add(new RescueJournalGateItem { Journal = journal, Trust = trust, Blocked = blocked, Reason = reason });
                }
                catch (Exception ex)
                {
                    result.Problems.Add($"检查 {journal.Path} 失败（状态未知，按阻塞处理）：{ex.Message}");
                }
            }

            // 防御：旧扫描计数只认 length>64，可能把非法短文件算空；如计数与探针判断不一致，也按未知阻塞。
            if (scan.NonEmptyJournalCount > 0 && result.BlockedCount == 0 && result.Problems.Count == 0)
                result.Problems.Add("扫描计数报告了非空日志，但可信探针没有对应的阻塞项（状态不一致）");
            return result;
        }
    }
}
