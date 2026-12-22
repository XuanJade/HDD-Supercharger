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
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 左侧导航项容器：在透明按钮**下方**绘制一块移动的选中高亮胶囊。
    ///
    /// 按钮本身保持透明（Ghost），高亮由本面板统一绘制；切换页面时用
    /// <see cref="UiAnimationClock"/> 让胶囊从旧位置平滑移动到新位置，
    /// 不额外常驻计时器；窗口隐藏时停止动画并直接对齐目标。
    /// </summary>
    internal sealed class NavItemsPanel : FlowLayoutPanel
    {
        private const double EaseRate = 24d;

        private AntdUI.Button? _selected;
        private IDisposable? _animation;
        private float _y;
        private float _h;
        private float _targetY;
        private float _targetH;
        private bool _hasIndicator;

        public NavItemsPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }

        public void SelectButton(AntdUI.Button? button, bool animate = true)
        {
            if (ReferenceEquals(_selected, button) && _hasIndicator) return;

            _selected = button;
            if (button == null || button.IsDisposed)
            {
                StopAnimation(snap: false);
                _hasIndicator = false;
                ResetTextColors();
                Invalidate();
                return;
            }

            _targetY = button.Top;
            _targetH = button.Height;
            if (!animate || !_hasIndicator || !Visible)
            {
                StopAnimation(snap: false);
                _y = _targetY;
                _h = _targetH;
                _hasIndicator = true;
                FinishTextColors();
                Invalidate();
                return;
            }

            // 高亮胶囊还在移动时，让新旧两项文字都保持可读：
            // 胶囊压住谁谁就用白字，离开后恢复正文色；动画结束再收口成新选中项白字。
            _hasIndicator = true;
            UpdateTextColors();
            if (_animation == null) _animation = UiAnimationClock.Shared.Subscribe(OnFrame);
            Invalidate();
        }

        private void SetButtonTextColor(AntdUI.Button button, bool active)
        {
            if (button.IsDisposed) return;
            // 用户 2026-12-22 指定：高亮文字保持白色；系统高对比度时改用系统 HighlightText（否则青底白字反而不够对比）。
            Color color = active
                ? (ThemeManager.IsHighContrast ? SystemColors.HighlightText : Color.White)
                : ThemeManager.Palette.TextPrimary;
            if (button.ForeColor != color) button.ForeColor = color;
        }

        /// <summary>
        /// 按胶囊**当前**位置刷新所有导航项文字色（白色 = 被胶囊压住）。
        /// 必须遍历全部导航项而不是只看"当前/上一次"两项：快速连续切页时旧动画可能被打断，
        /// 上一轮留下白字的项不在 _selected 里，只刷两项会永远残留白字。
        /// </summary>
        private void UpdateTextColors()
        {
            float center = _y + _h / 2f;
            foreach (Control child in Controls)
            {
                if (child is not AntdUI.Button button) continue;
                bool active = _hasIndicator && center >= button.Top && center <= button.Bottom;
                SetButtonTextColor(button, active);
            }
        }

        /// <summary>动画收口 / 直接切换：只有当前选中项是白字，其余所有导航项恢复正文色。</summary>
        private void FinishTextColors()
        {
            foreach (Control child in Controls)
            {
                if (child is not AntdUI.Button button) continue;
                SetButtonTextColor(button, ReferenceEquals(button, _selected));
            }
        }

        /// <summary>没有选中项（或选中项失效）时把所有导航项恢复正文色。</summary>
        private void ResetTextColors()
        {
            foreach (Control child in Controls)
            {
                if (child is not AntdUI.Button button) continue;
                SetButtonTextColor(button, active: false);
            }
        }

        private bool OnFrame(double dt)
        {
            if (IsDisposed || !Visible || _selected == null || _selected.IsDisposed)
            {
                _animation = null;
                if (!IsDisposed)
                {
                    if (_selected is { IsDisposed: false }) FinishTextColors();
                    else ResetTextColors();
                }
                return false;
            }

            // 布局变化（例如侧栏宽度变化）时也跟随目标按钮。
            _targetY = _selected.Top;
            _targetH = _selected.Height;

            double step = UiAnimationClock.Decay(EaseRate, dt);
            _y += (float)((_targetY - _y) * step);
            _h += (float)((_targetH - _h) * step);
            if (Math.Abs(_targetY - _y) < 0.15f && Math.Abs(_targetH - _h) < 0.15f)
            {
                _y = _targetY;
                _h = _targetH;
                _animation = null;
                FinishTextColors();
                Invalidate();
                return false;
            }

            UpdateTextColors();
            Invalidate();
            return true;
        }

        private void StopAnimation(bool snap)
        {
            _animation?.Dispose();
            _animation = null;
            if (snap && _selected is { IsDisposed: false })
            {
                _y = _selected.Top;
                _h = _selected.Height;
                FinishTextColors();
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_selected is { IsDisposed: false } && _hasIndicator && _animation == null)
            {
                _y = _targetY = _selected.Top;
                _h = _targetH = _selected.Height;
            }
            Invalidate();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible)
            {
                StopAnimation(snap: true);
            }
            else if (_selected is { IsDisposed: false })
            {
                _y = _targetY = _selected.Top;
                _h = _targetH = _selected.Height;
                FinishTextColors();
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!_hasIndicator || _selected == null || _selected.IsDisposed) return;

            int x = _selected.Left;
            int y = (int)Math.Round(_y);
            int w = _selected.Width;
            int h = Math.Max(0, (int)Math.Round(_h));
            if (w <= 0 || h <= 0) return;

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using GraphicsPath path = RoundedRect(new Rectangle(x, y, w, h), DpiScale.S(this, 12));
            using var brush = new SolidBrush(ThemeManager.Palette.Accent);
            e.Graphics.FillPath(brush, path);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) StopAnimation(snap: false);
            base.Dispose(disposing);
        }

        private static GraphicsPath RoundedRect(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Min(Math.Max(0, radius) * 2, Math.Min(rect.Width, rect.Height));
            if (d <= 0)
            {
                path.AddRectangle(rect);
                return path;
            }
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
