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
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FlyDisk.Models
{
    /// <summary>
    /// **用户配置**持久化：`%ProgramData%\FlyDisk\config.json`。
    ///
    /// 划分标准（与 <see cref="StateService"/> 配套）：这个文件里的每一项用户都可以直接编辑；
    /// 程序维护的状态在 `state.json`。文件带 <c>SchemaVersion</c>，**不做向后兼容**：
    /// 缺失 / 版本不符 / 解析失败 ⇒ 把旧文件改名留档（不覆盖已有备份），写出厂默认值。
    /// **读取失败（被占用 / 无权限等）不是损坏**：不重置、不改名、不给出厂默认值；
    /// <see cref="LastLoadError"/> 记录原因，且本次进程拒绝 Save 覆盖原文件，避免把原始配置冲掉。
    /// </summary>
    public static class ConfigService
    {
        private static readonly string ConfigPath = ServiceConstants.ConfigFilePath;

        /// <summary>最近一次"出厂重置"的原因（供启动流程落诊断日志；空 = 没有重置）</summary>
        public static string LastResetReason { get; private set; } = string.Empty;

        /// <summary>最近一次旧版配置迁移的说明（空 = 没有迁移）；供启动流程提示一次。</summary>
        public static string LastMigrationNotice { get; private set; } = string.Empty;

        /// <summary>最近一次读取 config.json 失败的原因（IO/权限；空 = 读取正常）。与 Reset 原因分开。</summary>
        public static string LastLoadError { get; private set; } = string.Empty;

        /// <summary>迁移成功但写回磁盘失败（调用方应明确告知，不得当作已落盘）。</summary>
        public static bool LastMigrationSaveFailed { get; private set; }

        /// <summary>测试钩子：把读写目标指向临时文件（生产不设置）。</summary>
        internal static string? PathOverrideForTests { get; set; }

        private static string CurrentPath => string.IsNullOrEmpty(PathOverrideForTests) ? ConfigPath : PathOverrideForTests!;

        public static DiskConfig Load()
        {
            LastResetReason = string.Empty;
            LastMigrationNotice = string.Empty;
            LastLoadError = string.Empty;
            LastMigrationSaveFailed = false;
            string path = CurrentPath;
            if (!File.Exists(path)) return NewDefault();

            // ① 读取失败（杀软/其它实例占用、权限）：不是文件内容坏，绝不当作出厂重置。
            string json;
            try
            {
                json = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                LastLoadError = ex.Message;
                return NewDefault();
            }

            // ② 读到文本之后才谈"内容损坏 → 留档并重置"。
            try
            {
                DiskConfig? config = JsonSerializer.Deserialize<DiskConfig>(json);
                if (config == null)
                {
                    return ResetToDefault("config.json 解析结果为空");
                }
                NormalizeCollections(config);
                if (TryMigrate(config, out string migrationNotice))
                {
                    LastMigrationNotice = migrationNotice;
                    if (!Save(config, out string migrationSaveError))
                    {
                        // 不能假装已迁移落盘；启动流程据此给出明确警告。
                        LastMigrationSaveFailed = true;
                        LastMigrationNotice = $"{migrationNotice}（写回失败：{migrationSaveError}）";
                    }
                    return config;
                }
                if (config.SchemaVersion != ServiceConstants.ConfigSchemaVersion)
                {
                    return ResetToDefault(
                        $"config.json 版本 {config.SchemaVersion} != {ServiceConstants.ConfigSchemaVersion}");
                }
                return config;
            }
            catch (Exception ex)
            {
                // 只有"读到了文本但内容不合格"才走这里：保留旧文件（唯一备份名）、出厂重置。
                return ResetToDefault(ex.Message);
            }
        }

        /// <summary>FD-036：JSON 的 null/数组中的 null 归一为可用空集合，不把可解释字段当作损坏配置。</summary>
        internal static void NormalizeCollections(DiskConfig config)
        {
            config.L2Disks = (config.L2Disks ?? new List<L2DiskConfig>()).Where(e => e != null).ToList();
            config.DiskModes = (config.DiskModes ?? new List<DiskModeConfig>()).Where(e => e != null).ToList();
        }

        /// <summary>
        /// W8.2-10（C-4）→ L1 方案 A：把 v2 / v3 旧配置迁移到当前 v4；返回 true 表示已迁移并需要写回。
        /// v2/v3 → v4 会按方案 A 关闭 EnableMemoryCache/EnablePreheat，其余配置（盘、L2、模式、阈值）原样保留；
        /// 旧配置里的 L1MaxBytes=0 仍表示"自动 25% 物理内存"。
        /// </summary>
        internal static bool TryMigrate(DiskConfig config, out string notice)
        {
            notice = string.Empty;
            if (config.SchemaVersion == ServiceConstants.ConfigSchemaVersion) return false;
            // 2026-12-17 L1 方案 A：v2/v3 旧配置迁移到 v4，默认关闭 L1 读缓存与 L2→L1 预热；
            // 其它用户配置（盘、L2、模式、阈值等）原样保留。既有 config.json 曾把旧默认 true
            // 显式写入，只有提升版本并迁移才能让方案 A 对老用户生效。
            if (config.SchemaVersion == 2 || config.SchemaVersion == 3)
            {
                int oldVersion = config.SchemaVersion;
                config.SchemaVersion = ServiceConstants.ConfigSchemaVersion;
                config.EnableMemoryCache = false;
                config.EnablePreheat = false;
                notice = $"config.json 已从版本 {oldVersion} 迁移到 {ServiceConstants.ConfigSchemaVersion}（采用 L1 方案 A：默认关闭 L1 读缓存与预热，其它配置保留）";
                return true;
            }
            return false;
        }

        /// <summary>
        /// 保存配置。**失败不吞**：返回 false 并给出原因，由调用方如实报错。
        /// </summary>
        public static bool Save(DiskConfig config, out string error)
        {
            error = string.Empty;
            if (LastLoadError.Length > 0)
            {
                // 上一次读取失败时内存里拿到的是出厂默认值；此时写回会覆盖用户原文件，必须拒绝。
                error = "上次读取 config.json 失败，尚未确认原文件内容；为保护原配置，本次不写入该文件（" + LastLoadError + "）";
                return false;
            }
            string tempPath = CurrentPath + ".tmp";
            try
            {
                Directory.CreateDirectory(ServiceConstants.DataDirectory);
                config.SchemaVersion = ServiceConstants.ConfigSchemaVersion;

                string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tempPath, json);
                string path = CurrentPath;
                if (File.Exists(path)) File.Replace(tempPath, path, null);
                else File.Move(tempPath, path);
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 清理失败无补救手段 */ }
                error = ex.Message;
                return false;
            }
        }

        private static DiskConfig NewDefault()
            => new() { SchemaVersion = ServiceConstants.ConfigSchemaVersion };

        private static DiskConfig ResetToDefault(string reason)
        {
            LastResetReason = reason;
            try
            {
                string path = CurrentPath;
                if (File.Exists(path)) File.Move(path, PickBackupPath(path), overwrite: false);
            }
            catch
            {
                // 改名失败也不拦启动：旧文件继续留在原地，下次启动会再试一次。
            }
            return NewDefault();
        }

        /// <summary>
        /// 选出不覆盖既有备份的留档文件名：优先 config.json.old，已存在则用带时间戳/序号的唯一名。
        /// 连续两次损坏重置不会把上一份 .old 冲掉。
        /// </summary>
        internal static string PickBackupPath(string path)
        {
            string candidate = path + ".old";
            if (!File.Exists(candidate)) return candidate;
            string stem = path + ".old." + DateTime.Now.ToString("yyyyMMddHHmmssfff");
            candidate = stem;
            for (int i = 1; File.Exists(candidate); i++) candidate = stem + "-" + i.ToString();
            return candidate;
        }
    }
}
