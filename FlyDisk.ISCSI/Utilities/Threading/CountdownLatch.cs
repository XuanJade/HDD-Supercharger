/* Copyright (C) 2016-2020 Tal Aloni <tal.aloni.il@gmail.com>. All rights reserved.
 * 
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 */
using System;
using System.Threading;

namespace Utilities
{
    /// <summary>
    /// FD-114：以单一锁状态机取代可被 Add(0) 重置的 EventWaitHandle 计数。
    /// 计数为 0 时所有等待者一次唤醒；之后真正的正数 Add 开始新一轮计数（RunningSCSICommands 会复用）。
    /// Add(0) 是空操作，绝不把已归零状态改回未置位；Decrement 不会把计数减成负数。
    /// </summary>
    public class CountdownLatch
    {
        private readonly object m_lock = new object();
        private int m_count;

        public CountdownLatch()
        {
        }

        public int Count
        {
            get { lock (m_lock) return m_count; }
        }

        public void Increment() => Add(1);

        public void Add(int value)
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), "CountdownLatch count cannot be reduced by Add");
            if (value == 0) return; // 0 不得重置已归零状态（FD-114 根因）
            lock (m_lock)
            {
                m_count = checked(m_count + value);
            }
        }

        public void Decrement()
        {
            lock (m_lock)
            {
                if (m_count <= 0) throw new InvalidOperationException("Count must be greater than 0");
                m_count--;
                if (m_count == 0) Monitor.PulseAll(m_lock);
            }
        }

        public void WaitUntilZero()
        {
            lock (m_lock)
            {
                while (m_count > 0) Monitor.Wait(m_lock);
            }
        }

        /// <summary>
        /// 等计数归零，最多等 <paramref name="timeoutMs"/> 毫秒；返回 false = 超时（计数仍 >0）。
        /// FD-114：用锁内 Monitor.Wait + 剩余预算，不再依赖会丢通知的 EventWaitHandle。
        /// </summary>
        public bool WaitUntilZero(int timeoutMs)
        {
            if (timeoutMs < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            lock (m_lock)
            {
                while (m_count > 0)
                {
                    if (timeoutMs == -1) { Monitor.Wait(m_lock); continue; }
                    int remaining = timeoutMs - (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);
                    if (remaining <= 0) return false;
                    Monitor.Wait(m_lock, remaining);
                }
                return true;
            }
        }
    }
}
