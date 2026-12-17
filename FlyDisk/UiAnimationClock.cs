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
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace FlyDisk
{
    /// <summary>
    /// 整个界面共用的动画时钟（2026-12-15，借鉴 Velt 的动画调度方式）。
    ///
    /// 规则：
    /// * 只有一个 WinForms Timer；没有订阅者时立即停止，不常驻空转；
    /// * 用 Stopwatch 计算真实 dt，并限制在 1–50 ms，掉帧时不会跳变；
    /// * 动画期间 timeBeginPeriod(1)，停止后 timeEndPeriod(1)；
    /// * 回调返回 false 即自动退订，平时不创建每帧临时对象。
    /// </summary>
    internal sealed class UiAnimationClock : IDisposable
    {
        private sealed class Subscription : IDisposable
        {
            private readonly UiAnimationClock _owner;
            public readonly Func<double, bool> Callback;
            public bool Active = true;

            public Subscription(UiAnimationClock owner, Func<double, bool> callback)
            {
                _owner = owner;
                Callback = callback;
            }

            public void Dispose()
            {
                if (!Active) return;
                Active = false;
                _owner.Remove(this);
            }
        }

        private static readonly Lazy<UiAnimationClock> LazyInstance = new(() => new UiAnimationClock());
        private const int FrameIntervalMs = 15;

        private readonly Timer _timer;
        private readonly Stopwatch _stopwatch = new();
        private readonly List<Subscription> _subscriptions = new();
        private Subscription[] _tickSnapshot = Array.Empty<Subscription>();
        private bool _ticking;
        private long _lastTicks;
        private bool _periodActive;

        public static UiAnimationClock Shared => LazyInstance.Value;

        private UiAnimationClock()
        {
            _timer = new Timer { Interval = FrameIntervalMs };
            _timer.Tick += OnTick;
        }

        public bool IsRunning => _timer.Enabled;

        public IDisposable Subscribe(Func<double, bool> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            var subscription = new Subscription(this, callback);
            _subscriptions.Add(subscription);
            if (!_timer.Enabled) StartTimer();
            return subscription;
        }

        /// <summary>指数趋近的步进比例：rate 越大越快，dt 越大这一步越大。</summary>
        public static double Decay(double rate, double dt) => 1d - Math.Exp(-rate * dt);

        private void StartTimer()
        {
            if (!_periodActive)
            {
                _periodActive = true;
                _ = TimeBeginPeriod(1);
            }
            _stopwatch.Restart();
            _lastTicks = 0;
            _timer.Start();
        }

        private void StopTimer()
        {
            _timer.Stop();
            _stopwatch.Stop();
            if (_periodActive)
            {
                _periodActive = false;
                _ = TimeEndPeriod(1);
            }
        }

        private void OnTick(object? sender, EventArgs e)
        {
            // 回调里若嵌套 DoEvents 等方式重入消息循环，跳过重入的这一次（快照数组正在使用中）
            if (_ticking) return;
            _ticking = true;
            try
            {
                TickFrame();
            }
            finally
            {
                _ticking = false;
            }
        }

        private void TickFrame()
        {
            long now = _stopwatch.ElapsedTicks;
            double dt = _lastTicks == 0
                ? 1d / 60d
                : (now - _lastTicks) / (double)Stopwatch.Frequency;
            _lastTicks = now;
            dt = Math.Clamp(dt, 0.001d, 0.05d);

            // 先拍一份快照再遍历：回调里退订自己 / 退订别的订阅 / 新加订阅都不会让索引错位，
            // 既不会跳过谁也不会重复调用；已退订的订阅在快照里 Active=false，直接跳过。
            // 快照数组复用，不产生每帧临时对象。
            int count = _subscriptions.Count;
            if (count == 0)
            {
                StopTimer();
                return;
            }
            if (_tickSnapshot.Length < count)
            {
                _tickSnapshot = new Subscription[Math.Max(count, _tickSnapshot.Length * 2)];
            }
            _subscriptions.CopyTo(_tickSnapshot, 0);

            try
            {
                for (int i = 0; i < count; i++)
                {
                    Subscription sub = _tickSnapshot[i];
                    if (!sub.Active) continue;

                    bool keep;
                    try
                    {
                        keep = sub.Callback(dt);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("UiAnimationClock callback failed: " + ex);
                        keep = false;
                    }
                    if (!keep && sub.Active) sub.Dispose();
                }
            }
            finally
            {
                Array.Clear(_tickSnapshot, 0, count);
            }

            if (_subscriptions.Count == 0) StopTimer();
        }

        private void Remove(Subscription subscription)
        {
            _subscriptions.Remove(subscription);
            if (_subscriptions.Count == 0 && _timer.Enabled) StopTimer();
        }

        public void Dispose()
        {
            StopTimer();
            _timer.Tick -= OnTick;
            _timer.Dispose();
        }

        #region Win32 API

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint milliseconds);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint milliseconds);

        #endregion
    }
}
