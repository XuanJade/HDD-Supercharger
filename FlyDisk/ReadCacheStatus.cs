using System.Collections.Generic;
using System.Linq;
using FlyDisk.Localization;
using FlyDisk.Models;

namespace FlyDisk
{
    /// <summary>
    /// FD-014：读缓存生效状态与“默认无读缓存”提示的纯判定/文案。
    /// 只读现有配置/快照，不自动开启 L1 或替用户启用 L2，也不把写模式误称为读缓存。
    /// </summary>
    internal static class ReadCacheStatus
    {
        /// <summary>L1 关闭且该盘没有有效 L2 时，读请求没有缓存可命中（直通）。</summary>
        internal static bool NeedsNoReadCacheConfirmation(bool l1Enabled, bool l2Enabled)
            => !l1Enabled && !l2Enabled;

        internal static string Key(bool l1Enabled, bool l2Enabled)
            => l1Enabled ? (l2Enabled ? "readcache.both" : "readcache.l1")
                           : (l2Enabled ? "readcache.l2" : "readcache.none");

        internal static string Describe(bool l1Enabled, bool l2Enabled)
            => Locale.T(Key(l1Enabled, l2Enabled));

        internal static string DescribeStats(CacheStats? stats)
            => stats == null ? Locale.T("readcache.unknown")
                : Describe(stats.EnableMemoryCache, stats.SsdCacheEnabled);

        /// <summary>多盘状态栏用：同状态合并，混合配置分别列出（不把各盘不同状态误写成单盘结论）。</summary>
        internal static string DescribeConfigurations(IEnumerable<(bool L1, bool L2)> configs)
        {
            List<string> keys = configs.Select(c => Key(c.L1, c.L2)).Distinct().ToList();
            if (keys.Count == 0) return Locale.T("readcache.unknown");
            if (keys.Count == 1) return Locale.T(keys[0]);
            return string.Join(" / ", keys.Select(Locale.T));
        }

        /// <summary>
        /// 2026-12-25：右下角状态栏的紧凑读缓存标签（如 L1+L2 / L1 only / 直通）。
        /// 长文案（"readcache.*"）仍给检查器/提示等有足够空间的地方用；这里在 1 行内说清。
        /// </summary>
        internal static string DescribeConfigurationsShort(IEnumerable<(bool L1, bool L2)> configs)
        {
            List<string> keys = configs.Select(c => Key(c.L1, c.L2)).Distinct().ToList();
            if (keys.Count == 0) return Locale.T("readcache.short.unknown");
            return string.Join("/", keys.Select(k => Locale.T(ShortKey(k))));
        }

        private static string ShortKey(string key) => key switch
        {
            "readcache.both" => "readcache.short.both",
            "readcache.l1" => "readcache.short.l1",
            "readcache.l2" => "readcache.short.l2",
            "readcache.none" => "readcache.short.none",
            _ => "readcache.short.unknown",
        };
    }
}
