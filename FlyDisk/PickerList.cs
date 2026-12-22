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
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// PickerForm 用的 AntdUI 行列表（2026-12-11）。
    ///
    /// 原实现是 ListBox / CheckedListBox；AntdUI 没有等价的列表框，这里用
    /// "一行一张 12px 圆角卡片 + 30px RoundedCheckbox" 实现同样的语义：
    /// * 单选：点一行选中；双击直接确认；
    /// * 多选：复选框决定选哪些，行高亮只决定右侧详情；
    /// * 对外仍暴露 SelectedIndex / CheckedIndices / SetItemChecked / ItemCheck，
    ///   让 PickerForm 的校验、冲突和详情逻辑不用重写。
    /// </summary>
    public sealed class PickerList : FlowLayoutPanel
    {
        private sealed class Row
        {
            public AntdUI.Panel Panel = null!;
            public RoundedCheckbox Box = null!;
        }

        private readonly List<Row> _rows = new();
        private readonly bool _multi;
        private int _selectedIndex = -1;
        private bool _suppressCheck;

        public event EventHandler? SelectedIndexChanged;
        public event ItemCheckEventHandler? ItemCheck;
        public event EventHandler? DoubleClickRow;

        public PickerList(bool multi)
        {
            _multi = multi;
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            AutoScroll = true;
            BackColor = Color.Transparent;
            Padding = new Padding(0, 0, 6, 0);
            // FD-032：键盘可操作：Tab 聚焦列表，上下移动选中行，空格切换勾选、Enter 确认。
            TabStop = true;
            SetStyle(ControlStyles.Selectable, true);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.Up || key == Keys.Down || key == Keys.Home || key == Keys.End ||
                key == Keys.Space || key == Keys.Enter)
                return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_rows.Count == 0) return;
            int next = _selectedIndex;
            switch (e.KeyCode)
            {
                case Keys.Down: next = _selectedIndex < 0 ? 0 : Math.Min(_rows.Count - 1, _selectedIndex + 1); break;
                case Keys.Up: next = _selectedIndex < 0 ? 0 : Math.Max(0, _selectedIndex - 1); break;
                case Keys.Home: next = 0; break;
                case Keys.End: next = _rows.Count - 1; break;
                case Keys.Space:
                    if (_multi && _selectedIndex >= 0)
                    {
                        RoundedCheckbox box = _rows[_selectedIndex].Box;
                        box.Checked = !box.Checked;   // 触发 CheckedChanged → ItemCheck
                        e.Handled = true;
                    }
                    return;
                case Keys.Enter:
                    if (_selectedIndex >= 0) { DoubleClickRow?.Invoke(this, EventArgs.Empty); e.Handled = true; }
                    return;
                default: return;
            }
            if (next >= 0 && next < _rows.Count)
            {
                SelectedIndex = next;
                ScrollControlIntoView(_rows[next].Panel);
                e.Handled = true;
            }
        }

        public int Count => _rows.Count;

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                if (value < -1 || value >= _rows.Count) value = -1;
                if (_selectedIndex == value)
                {
                    StyleRows();
                    return;
                }
                _selectedIndex = value;
                if (_multi && value >= 0)
                {
                    // 多选：选中行只用于显示详情，不改变勾选。
                }
                else if (!_multi && value >= 0)
                {
                    _suppressCheck = true;
                    for (int i = 0; i < _rows.Count; i++) _rows[i].Box.Checked = i == value;
                    _suppressCheck = false;
                }
                StyleRows();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public IReadOnlyList<int> CheckedIndices
        {
            get
            {
                var list = new List<int>();
                for (int i = 0; i < _rows.Count; i++)
                    if (_rows[i].Box.Checked) list.Add(i);
                return list;
            }
        }

        public void Add(string text)
        {
            int index = _rows.Count;
            var panel = new AntdUI.Panel
            {
                Height = 64,
                Width = Math.Max(240, ClientSize.Width - 14),
                Margin = new Padding(0, 0, 0, 6),
                Radius = UIThemeHelper.ControlRadius,
                BorderWidth = 1f,
                BackColor = ThemeManager.Palette.CardBg,
                Tag = "ui:card",
            };
            var box = new RoundedCheckbox
            {
                Location = new Point(10, 10),
                Size = new Size(Math.Max(200, panel.Width - 20), 44),
                Text = text,
                Checked = false,
            };
            panel.Controls.Add(box);
            box.Click += (s, e) => SelectedIndex = index;
            box.DoubleClick += (s, e) => DoubleClickRow?.Invoke(this, EventArgs.Empty);
            box.CheckedChanged += (s, e) =>
            {
                if (_suppressCheck) return;
                if (!_multi)
                {
                    _suppressCheck = true;
                    for (int i = 0; i < _rows.Count; i++) _rows[i].Box.Checked = i == index;
                    _suppressCheck = false;
                }
                SelectedIndex = index;
                ItemCheck?.Invoke(this, new ItemCheckEventArgs(index,
                    box.Checked ? CheckState.Checked : CheckState.Unchecked,
                    box.Checked ? CheckState.Unchecked : CheckState.Checked));
            };
            _rows.Add(new Row { Panel = panel, Box = box });
            Controls.Add(panel);
        }

        public void SetItemChecked(int index, bool value)
        {
            if (index < 0 || index >= _rows.Count) return;
            _suppressCheck = true;
            _rows[index].Box.Checked = value;
            _suppressCheck = false;
        }

        public void ClearItems()
        {
            _selectedIndex = -1;
            foreach (Row row in _rows)
            {
                Controls.Remove(row.Panel);
                row.Panel.Dispose();
            }
            _rows.Clear();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            int width = Math.Max(240, ClientSize.Width - 14);
            foreach (Row row in _rows)
            {
                row.Panel.Width = width;
                row.Box.Width = Math.Max(200, width - 20);
            }
        }

        private void StyleRows()
        {
            ThemePalette p = ThemeManager.Palette;
            for (int i = 0; i < _rows.Count; i++)
            {
                Row row = _rows[i];
                bool selected = i == _selectedIndex;
                row.Panel.BackColor = selected ? p.AccentSoft : p.CardBg;
                row.Panel.Back = selected ? p.AccentSoft : p.CardBg;
                row.Panel.BorderColor = selected ? p.Accent : p.Border;
            }
        }
    }
}
