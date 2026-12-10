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
// 2026-12-09（UI 左导航重构，施工计划第 1 批）：
//   - 删除顶部 MenuStrip（含下拉二级菜单）与"机械硬盘块级加速器"副标题；
//   - 新增左侧导航栏 navRail（NavRailPanel，宽 NavWidth）与右侧内容区 pageHost；
//   - 语言选择从菜单搬到侧栏左下角（comboLanguage）；
//   - 窗口放大到 1024x680 并允许缩放（最小 900x600）。

using System.Drawing;
using System.Windows.Forms;
using FlyDisk.Theming;

namespace FlyDisk
{
    partial class Form1
    {
        /// <summary>左侧导航栏宽度（px）。内容区 = 窗口宽 - 本值。</summary>
        private const int NavWidth = 170;

        /// <summary>
        ///  Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        ///  Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        /// <summary>
        ///  Required method for Designer support - do not modify
        ///  the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            navRail = new NavRailPanel();
            navItems = new FlowLayoutPanel();
            btnNavHome = new NavButton();
            btnNavSettings = new NavButton();
            btnNavMode = new NavButton();
            btnNavReonline = new NavButton();
            btnNavTools = new NavButton();
            navBottom = new Panel();
            starPanel = new Panel();
            lblStarHint = new Label();
            picGitHub = new PictureBox();
            comboLanguage = new ComboBox();
            pageHost = new Panel();
            pageHome = new Panel();
            txtLog = new TextBox();
            panelCards = new Panel();
            lblCardsTitle = new Label();
            cardsFlow = new FlowLayoutPanel();
            panelTrivia = new Panel();
            lblTriviaCaption = new Label();
            lblTriviaBody = new Label();
            btnStartStop = new Button();
            statusStrip1 = new StatusStrip();
            lblTargetStatus = new ToolStripStatusLabel();
            lblModeStatus = new ToolStripStatusLabel();
            navRail.SuspendLayout();
            navItems.SuspendLayout();
            navBottom.SuspendLayout();
            starPanel.SuspendLayout();
            ((System.ComponentModel.ISupportInitialize)picGitHub).BeginInit();
            pageHost.SuspendLayout();
            pageHome.SuspendLayout();
            panelCards.SuspendLayout();
            panelTrivia.SuspendLayout();
            statusStrip1.SuspendLayout();
            SuspendLayout();
            // 
            // navRail（左侧导航栏）
            // 
            navRail.Dock = DockStyle.Left;
            navRail.Name = "navRail";
            navRail.Size = new Size(NavWidth, 640);
            navRail.TabIndex = 0;
            navRail.Controls.Add(navItems);
            navRail.Controls.Add(navBottom);
            // 
            // navItems（导航项：从上到下，文字居中）
            // 
            navItems.Dock = DockStyle.Top;
            navItems.FlowDirection = FlowDirection.TopDown;
            navItems.WrapContents = false;
            navItems.Padding = new Padding(8, 12, 8, 0);
            navItems.Name = "navItems";
            navItems.Size = new Size(NavWidth, 12 + 5 * 46);
            navItems.TabIndex = 0;
            navItems.Controls.Add(btnNavHome);
            navItems.Controls.Add(btnNavSettings);
            navItems.Controls.Add(btnNavMode);
            navItems.Controls.Add(btnNavReonline);
            navItems.Controls.Add(btnNavTools);
            // 
            // 五个导航项：宽度铺满（NavWidth - 左右各 8），高 44，文字居中
            // 
            foreach (NavButton nav in new[] { btnNavHome, btnNavSettings, btnNavMode, btnNavReonline, btnNavTools })
            {
                nav.AutoSize = false;
                nav.Size = new Size(NavWidth - 16, 44);
                nav.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Regular, GraphicsUnit.Point, 134);
            }
            btnNavHome.Name = "btnNavHome";
            btnNavHome.TabIndex = 0;
            btnNavHome.Text = "机械增压";
            btnNavSettings.Name = "btnNavSettings";
            btnNavSettings.TabIndex = 1;
            btnNavSettings.Text = "快速设置";
            btnNavMode.Name = "btnNavMode";
            btnNavMode.TabIndex = 2;
            btnNavMode.Text = "模式选择";
            btnNavReonline.Name = "btnNavReonline";
            btnNavReonline.TabIndex = 3;
            btnNavReonline.Text = "重联硬盘";
            btnNavTools.Name = "btnNavTools";
            btnNavTools.TabIndex = 4;
            btnNavTools.Text = "快捷工具";
            // 
            // navBottom（侧栏底部：star 提示 + 语言）
            // 
            navBottom.Dock = DockStyle.Bottom;
            navBottom.Name = "navBottom";
            navBottom.Size = new Size(NavWidth, 118);
            navBottom.Padding = new Padding(8, 4, 8, 6);
            navBottom.TabIndex = 1;
            navBottom.Controls.Add(starPanel);
            navBottom.Controls.Add(comboLanguage);
            // 
            // starPanel（提示语 + 徽标，点一下进仓库）
            // 
            starPanel.Dock = DockStyle.Top;
            starPanel.Name = "starPanel";
            starPanel.Size = new Size(NavWidth - 16, 78);
            starPanel.TabIndex = 0;
            starPanel.Controls.Add(lblStarHint);
            starPanel.Controls.Add(picGitHub);
            // 
            // lblStarHint
            // 
            lblStarHint.Dock = DockStyle.Top;
            lblStarHint.AutoSize = false;
            // 灰色 ⇒ 主题层按「次要文字」上色（见 ThemeManager.ResolveRole），深浅色下都是柔和的提示色。
            lblStarHint.ForeColor = Color.Gray;
            lblStarHint.Location = new Point(0, 0);
            lblStarHint.Name = "lblStarHint";
            lblStarHint.Size = new Size(NavWidth - 16, 48);
            lblStarHint.TabIndex = 0;
            lblStarHint.Text = "感觉好用的话，去给作者点个小星星";
            lblStarHint.TextAlign = ContentAlignment.MiddleCenter;
            lblStarHint.Cursor = Cursors.Hand;
            lblStarHint.Click += OpenGitHubRepo;
            // 
            // picGitHub
            // 
            picGitHub.Cursor = Cursors.Hand;
            picGitHub.Name = "picGitHub";
            picGitHub.SizeMode = PictureBoxSizeMode.AutoSize;
            picGitHub.TabStop = false;
            // 图片是**运行时**从 shields.io 下的（见 Form1.LoadGitHubBadge）：下到之前先藏着，
            // 免得先闪一个空框；位置由 CenterStarPanel 居中。
            picGitHub.Visible = false;
            picGitHub.Click += OpenGitHubRepo;
            // 
            // comboLanguage（语言：固定在左下角）
            // 
            comboLanguage.Dock = DockStyle.Bottom;
            comboLanguage.DropDownStyle = ComboBoxStyle.DropDownList;
            comboLanguage.FlatStyle = FlatStyle.Flat;
            comboLanguage.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point, 134);
            comboLanguage.Name = "comboLanguage";
            comboLanguage.Size = new Size(NavWidth - 16, 26);
            comboLanguage.TabIndex = 1;
            // 
            // pageHost（右侧内容区：页面都挂在这里）
            // 
            pageHost.Dock = DockStyle.Fill;
            pageHost.Name = "pageHost";
            pageHost.Size = new Size(854, 640);
            pageHost.TabIndex = 1;
            pageHost.Controls.Add(pageHome);
            // 
            // pageHome（主页：启动按钮 + 日志框；第 2 批会改成两个信息区）
            // 
            pageHome.Dock = DockStyle.Fill;
            pageHome.Name = "pageHome";
            pageHome.Padding = new Padding(16);
            pageHome.Size = new Size(854, 640);
            pageHome.TabIndex = 0;
            pageHome.Controls.Add(txtLog);
            pageHome.Controls.Add(panelCards);
            pageHome.Controls.Add(panelTrivia);
            pageHome.Controls.Add(btnStartStop);
            // 
            // txtLog
            // 
            txtLog.BackColor = Color.White;
            txtLog.ForeColor = Color.Black;
            txtLog.Dock = DockStyle.Fill;
            txtLog.Multiline = true;
            txtLog.Name = "txtLog";
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.TabIndex = 1;
            // 
            // btnStartStop（主按钮；第 2 批会重排主页）
            // 
            btnStartStop.Dock = DockStyle.Top;
            btnStartStop.Font = new Font("Microsoft YaHei UI", 18F, FontStyle.Bold, GraphicsUnit.Point, 134);
            btnStartStop.Name = "btnStartStop";
            btnStartStop.Size = new Size(822, 64);
            btnStartStop.TabIndex = 0;
            btnStartStop.Text = "启动加速";
            btnStartStop.UseVisualStyleBackColor = true;
            btnStartStop.Click += btnStartStop_Click;
            // 
            // panelCards（主页右列：已加速硬盘的状态卡片，需求 4）
            // 
            panelCards.Dock = DockStyle.Right;
            panelCards.Name = "panelCards";
            panelCards.Padding = new Padding(12, 0, 0, 0);
            panelCards.Size = new Size(320, 500);
            panelCards.TabIndex = 2;
            panelCards.Controls.Add(cardsFlow);
            panelCards.Controls.Add(lblCardsTitle);
            // 
            // lblCardsTitle
            // 
            lblCardsTitle.Dock = DockStyle.Top;
            lblCardsTitle.AutoSize = false;
            lblCardsTitle.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold, GraphicsUnit.Point, 134);
            lblCardsTitle.Location = new Point(12, 0);
            lblCardsTitle.Name = "lblCardsTitle";
            lblCardsTitle.Size = new Size(308, 26);
            lblCardsTitle.TabIndex = 0;
            lblCardsTitle.Text = "正在加速的硬盘";
            // 
            // cardsFlow（每块盘一张卡片；会话变化时由 Form1.UpdateSessionCards 重建）
            // 
            cardsFlow.Dock = DockStyle.Fill;
            cardsFlow.FlowDirection = FlowDirection.TopDown;
            cardsFlow.WrapContents = false;
            cardsFlow.AutoScroll = true;
            cardsFlow.Name = "cardsFlow";
            cardsFlow.Padding = new Padding(0, 2, 0, 0);
            cardsFlow.TabIndex = 1;
            // 
            // panelTrivia（主页底部：机械硬盘小知识，需求 5）
            // 
            panelTrivia.Dock = DockStyle.Bottom;
            panelTrivia.Name = "panelTrivia";
            panelTrivia.Padding = new Padding(10, 6, 10, 8);
            panelTrivia.Size = new Size(822, 86);
            panelTrivia.TabIndex = 3;
            panelTrivia.Controls.Add(lblTriviaBody);
            panelTrivia.Controls.Add(lblTriviaCaption);
            // 
            // lblTriviaCaption
            // 
            lblTriviaCaption.Dock = DockStyle.Top;
            lblTriviaCaption.AutoSize = false;
            lblTriviaCaption.ForeColor = Color.Gray;
            lblTriviaCaption.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point, 134);
            lblTriviaCaption.Location = new Point(10, 6);
            lblTriviaCaption.Name = "lblTriviaCaption";
            lblTriviaCaption.Size = new Size(802, 18);
            lblTriviaCaption.TabIndex = 0;
            lblTriviaCaption.Text = "机械硬盘小知识";
            lblTriviaCaption.TextAlign = ContentAlignment.MiddleLeft;
            // 
            // lblTriviaBody
            // 
            lblTriviaBody.Dock = DockStyle.Fill;
            lblTriviaBody.AutoSize = false;
            lblTriviaBody.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Regular, GraphicsUnit.Point, 134);
            lblTriviaBody.Location = new Point(10, 24);
            lblTriviaBody.Name = "lblTriviaBody";
            lblTriviaBody.Size = new Size(802, 54);
            lblTriviaBody.TabIndex = 1;
            lblTriviaBody.Text = string.Empty;
            lblTriviaBody.TextAlign = ContentAlignment.MiddleLeft;
            // 
            // statusStrip1（横跨底部：iSCSI 状态 + 模式计数）
            // 
            statusStrip1.Items.AddRange(new ToolStripItem[] { lblTargetStatus, lblModeStatus });
            statusStrip1.Name = "statusStrip1";
            statusStrip1.Size = new Size(1024, 22);
            statusStrip1.TabIndex = 2;
            statusStrip1.Text = "statusStrip1";
            // 
            // lblTargetStatus
            // 
            lblTargetStatus.Name = "lblTargetStatus";
            lblTargetStatus.Size = new Size(77, 17);
            lblTargetStatus.Spring = true;
            lblTargetStatus.Text = "iSCSI 未监听";
            // 
            // lblModeStatus
            // 
            lblModeStatus.Name = "lblModeStatus";
            lblModeStatus.Size = new Size(77, 17);
            lblModeStatus.Text = "未加速";
            lblModeStatus.TextAlign = ContentAlignment.MiddleRight;
            // 
            // Form1
            // 
            AutoScaleDimensions = new SizeF(7F, 17F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(1024, 680);
            MinimumSize = new Size(900, 600);
            Controls.Add(pageHost);
            Controls.Add(navRail);
            Controls.Add(statusStrip1);
            ForeColor = SystemColors.ControlText;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            Name = "Form1";
            StartPosition = FormStartPosition.CenterScreen;
            Text = "FlyDisk - 机械硬盘加速器";
            Load += Form1_Load;
            statusStrip1.ResumeLayout(false);
            statusStrip1.PerformLayout();
            pageHome.ResumeLayout(false);
            pageHome.PerformLayout();
            panelCards.ResumeLayout(false);
            panelCards.PerformLayout();
            panelTrivia.ResumeLayout(false);
            pageHost.ResumeLayout(false);
            ((System.ComponentModel.ISupportInitialize)picGitHub).EndInit();
            starPanel.ResumeLayout(false);
            starPanel.PerformLayout();
            navBottom.ResumeLayout(false);
            navItems.ResumeLayout(false);
            navRail.ResumeLayout(false);
            ResumeLayout(false);
            PerformLayout();
        }

        #endregion

        private NavRailPanel navRail;
        private FlowLayoutPanel navItems;
        private NavButton btnNavHome;
        private NavButton btnNavSettings;
        private NavButton btnNavMode;
        private NavButton btnNavReonline;
        private NavButton btnNavTools;
        private Panel navBottom;
        private Panel starPanel;
        private Label lblStarHint;
        private System.Windows.Forms.PictureBox picGitHub;
        private ComboBox comboLanguage;
        private Panel pageHost;
        private Panel pageHome;
        private Panel panelCards;
        private Label lblCardsTitle;
        private FlowLayoutPanel cardsFlow;
        private Panel panelTrivia;
        private Label lblTriviaCaption;
        private Label lblTriviaBody;
        private System.Windows.Forms.TextBox txtLog;
        private System.Windows.Forms.Button btnStartStop;
        private StatusStrip statusStrip1;
        private ToolStripStatusLabel lblTargetStatus;
        private ToolStripStatusLabel lblModeStatus;
    }
}
