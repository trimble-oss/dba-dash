namespace DBADashGUI.AgentJobs
{
    partial class AgentJobThresholdsConfig
    {
        /// <summary>
        /// Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        /// Clean up any resources being used.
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
        /// Required method for Designer support - do not modify
        /// the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            pnlThresholds = new System.Windows.Forms.Panel();
            chkIgnoreCancelled = new System.Windows.Forms.CheckBox();
            chkAgentIsRunningCheck = new System.Windows.Forms.CheckBox();
            chkLastFailIsCritical = new System.Windows.Forms.CheckBox();
            chkLastFailIsWarning = new System.Windows.Forms.CheckBox();
            numJobStep7DaysWarning = new System.Windows.Forms.NumericUpDown();
            numJobStep7DaysCritical = new System.Windows.Forms.NumericUpDown();
            chkJobStep7Days = new System.Windows.Forms.CheckBox();
            numJobStep24HrsWarning = new System.Windows.Forms.NumericUpDown();
            numJobStep24HrsCritical = new System.Windows.Forms.NumericUpDown();
            chkJobStep24Hrs = new System.Windows.Forms.CheckBox();
            numFailCount7DaysWarning = new System.Windows.Forms.NumericUpDown();
            numFailCount7DaysCritical = new System.Windows.Forms.NumericUpDown();
            chkFailCount7Days = new System.Windows.Forms.CheckBox();
            numFailCount24HrsWarning = new System.Windows.Forms.NumericUpDown();
            numFailCount24HrsCritical = new System.Windows.Forms.NumericUpDown();
            label13 = new System.Windows.Forms.Label();
            label14 = new System.Windows.Forms.Label();
            numTimeSinceLastSucceededWarning = new System.Windows.Forms.NumericUpDown();
            numTimeSinceLastSucceededCritical = new System.Windows.Forms.NumericUpDown();
            label10 = new System.Windows.Forms.Label();
            label8 = new System.Windows.Forms.Label();
            chkFailCount24Hrs = new System.Windows.Forms.CheckBox();
            chkTimeSinceLastSucceeded = new System.Windows.Forms.CheckBox();
            chkTimeSinceLast = new System.Windows.Forms.CheckBox();
            label7 = new System.Windows.Forms.Label();
            label9 = new System.Windows.Forms.Label();
            numTimeSinceLastWarning = new System.Windows.Forms.NumericUpDown();
            numTimeSinceLastCritical = new System.Windows.Forms.NumericUpDown();
            chkInherit = new System.Windows.Forms.CheckBox();
            bttnUpdate = new System.Windows.Forms.Button();
            pnlThresholds.SuspendLayout();
            ((System.ComponentModel.ISupportInitialize)numJobStep7DaysWarning).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numJobStep7DaysCritical).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numJobStep24HrsWarning).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numJobStep24HrsCritical).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numFailCount7DaysWarning).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numFailCount7DaysCritical).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numFailCount24HrsWarning).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numFailCount24HrsCritical).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numTimeSinceLastSucceededWarning).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numTimeSinceLastSucceededCritical).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numTimeSinceLastWarning).BeginInit();
            ((System.ComponentModel.ISupportInitialize)numTimeSinceLastCritical).BeginInit();
            SuspendLayout();
            // 
            // pnlThresholds
            // 
            pnlThresholds.Controls.Add(chkIgnoreCancelled);
            pnlThresholds.Controls.Add(chkAgentIsRunningCheck);
            pnlThresholds.Controls.Add(chkLastFailIsCritical);
            pnlThresholds.Controls.Add(chkLastFailIsWarning);
            pnlThresholds.Controls.Add(numJobStep7DaysWarning);
            pnlThresholds.Controls.Add(numJobStep7DaysCritical);
            pnlThresholds.Controls.Add(chkJobStep7Days);
            pnlThresholds.Controls.Add(numJobStep24HrsWarning);
            pnlThresholds.Controls.Add(numJobStep24HrsCritical);
            pnlThresholds.Controls.Add(chkJobStep24Hrs);
            pnlThresholds.Controls.Add(numFailCount7DaysWarning);
            pnlThresholds.Controls.Add(numFailCount7DaysCritical);
            pnlThresholds.Controls.Add(chkFailCount7Days);
            pnlThresholds.Controls.Add(numFailCount24HrsWarning);
            pnlThresholds.Controls.Add(numFailCount24HrsCritical);
            pnlThresholds.Controls.Add(label13);
            pnlThresholds.Controls.Add(label14);
            pnlThresholds.Controls.Add(numTimeSinceLastSucceededWarning);
            pnlThresholds.Controls.Add(numTimeSinceLastSucceededCritical);
            pnlThresholds.Controls.Add(label10);
            pnlThresholds.Controls.Add(label8);
            pnlThresholds.Controls.Add(chkFailCount24Hrs);
            pnlThresholds.Controls.Add(chkTimeSinceLastSucceeded);
            pnlThresholds.Controls.Add(chkTimeSinceLast);
            pnlThresholds.Controls.Add(label7);
            pnlThresholds.Controls.Add(label9);
            pnlThresholds.Controls.Add(numTimeSinceLastWarning);
            pnlThresholds.Controls.Add(numTimeSinceLastCritical);
            pnlThresholds.Location = new System.Drawing.Point(13, 50);
            pnlThresholds.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            pnlThresholds.Name = "pnlThresholds";
            pnlThresholds.Size = new System.Drawing.Size(607, 340);
            pnlThresholds.TabIndex = 2;
            // 
            // chkIgnoreCancelled
            // 
            chkIgnoreCancelled.AutoSize = true;
            chkIgnoreCancelled.Location = new System.Drawing.Point(13, 248);
            chkIgnoreCancelled.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkIgnoreCancelled.Name = "chkIgnoreCancelled";
            chkIgnoreCancelled.Size = new System.Drawing.Size(393, 24);
            chkIgnoreCancelled.TabIndex = 21;
            chkIgnoreCancelled.Text = "Ignore Cancelled (don't count cancelled jobs as failed)";
            chkIgnoreCancelled.UseVisualStyleBackColor = true;
            // 
            // chkAgentIsRunningCheck
            // 
            chkAgentIsRunningCheck.AutoSize = true;
            chkAgentIsRunningCheck.Checked = true;
            chkAgentIsRunningCheck.CheckState = System.Windows.Forms.CheckState.Checked;
            chkAgentIsRunningCheck.Location = new System.Drawing.Point(402, 286);
            chkAgentIsRunningCheck.Name = "chkAgentIsRunningCheck";
            chkAgentIsRunningCheck.Size = new System.Drawing.Size(186, 24);
            chkAgentIsRunningCheck.TabIndex = 63;
            chkAgentIsRunningCheck.Text = "Agent Is Running Check";
            chkAgentIsRunningCheck.UseVisualStyleBackColor = true;
            // 
            // chkLastFailIsCritical
            // 
            chkLastFailIsCritical.AutoSize = true;
            chkLastFailIsCritical.Checked = true;
            chkLastFailIsCritical.CheckState = System.Windows.Forms.CheckState.Checked;
            chkLastFailIsCritical.Location = new System.Drawing.Point(228, 286);
            chkLastFailIsCritical.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkLastFailIsCritical.Name = "chkLastFailIsCritical";
            chkLastFailIsCritical.Size = new System.Drawing.Size(147, 24);
            chkLastFailIsCritical.TabIndex = 62;
            chkLastFailIsCritical.Text = "Last Fail Is Critical";
            chkLastFailIsCritical.UseVisualStyleBackColor = true;
            chkLastFailIsCritical.CheckedChanged += ChkLastFailIsCritical_CheckedChanged;
            // 
            // chkLastFailIsWarning
            // 
            chkLastFailIsWarning.AutoSize = true;
            chkLastFailIsWarning.Location = new System.Drawing.Point(13, 286);
            chkLastFailIsWarning.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkLastFailIsWarning.Name = "chkLastFailIsWarning";
            chkLastFailIsWarning.Size = new System.Drawing.Size(156, 24);
            chkLastFailIsWarning.TabIndex = 61;
            chkLastFailIsWarning.Text = "Last Fail Is Warning";
            chkLastFailIsWarning.UseVisualStyleBackColor = true;
            chkLastFailIsWarning.CheckedChanged += ChkLastFailIsWarning_CheckedChanged;
            // 
            // numJobStep7DaysWarning
            // 
            numJobStep7DaysWarning.Enabled = false;
            numJobStep7DaysWarning.Location = new System.Drawing.Point(228, 144);
            numJobStep7DaysWarning.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numJobStep7DaysWarning.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numJobStep7DaysWarning.Name = "numJobStep7DaysWarning";
            numJobStep7DaysWarning.Size = new System.Drawing.Size(100, 27);
            numJobStep7DaysWarning.TabIndex = 13;
            numJobStep7DaysWarning.Value = new decimal(new int[] { 1, 0, 0, 0 });
            // 
            // numJobStep7DaysCritical
            // 
            numJobStep7DaysCritical.Enabled = false;
            numJobStep7DaysCritical.Location = new System.Drawing.Point(402, 144);
            numJobStep7DaysCritical.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numJobStep7DaysCritical.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numJobStep7DaysCritical.Name = "numJobStep7DaysCritical";
            numJobStep7DaysCritical.Size = new System.Drawing.Size(100, 27);
            numJobStep7DaysCritical.TabIndex = 14;
            numJobStep7DaysCritical.Value = new decimal(new int[] { 100, 0, 0, 0 });
            // 
            // chkJobStep7Days
            // 
            chkJobStep7Days.AutoSize = true;
            chkJobStep7Days.Location = new System.Drawing.Point(13, 145);
            chkJobStep7Days.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkJobStep7Days.Name = "chkJobStep7Days";
            chkJobStep7Days.Size = new System.Drawing.Size(162, 24);
            chkJobStep7Days.TabIndex = 12;
            chkJobStep7Days.Text = "Job Step Fail 7 Days";
            chkJobStep7Days.UseVisualStyleBackColor = true;
            chkJobStep7Days.CheckedChanged += ChkJobStep7Days_CheckedChanged;
            // 
            // numJobStep24HrsWarning
            // 
            numJobStep24HrsWarning.Enabled = false;
            numJobStep24HrsWarning.Location = new System.Drawing.Point(228, 110);
            numJobStep24HrsWarning.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numJobStep24HrsWarning.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numJobStep24HrsWarning.Name = "numJobStep24HrsWarning";
            numJobStep24HrsWarning.Size = new System.Drawing.Size(100, 27);
            numJobStep24HrsWarning.TabIndex = 10;
            numJobStep24HrsWarning.Value = new decimal(new int[] { 1, 0, 0, 0 });
            // 
            // numJobStep24HrsCritical
            // 
            numJobStep24HrsCritical.Enabled = false;
            numJobStep24HrsCritical.Location = new System.Drawing.Point(402, 110);
            numJobStep24HrsCritical.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numJobStep24HrsCritical.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numJobStep24HrsCritical.Name = "numJobStep24HrsCritical";
            numJobStep24HrsCritical.Size = new System.Drawing.Size(100, 27);
            numJobStep24HrsCritical.TabIndex = 11;
            numJobStep24HrsCritical.Value = new decimal(new int[] { 100, 0, 0, 0 });
            // 
            // chkJobStep24Hrs
            // 
            chkJobStep24Hrs.AutoSize = true;
            chkJobStep24Hrs.Location = new System.Drawing.Point(13, 111);
            chkJobStep24Hrs.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkJobStep24Hrs.Name = "chkJobStep24Hrs";
            chkJobStep24Hrs.Size = new System.Drawing.Size(153, 24);
            chkJobStep24Hrs.TabIndex = 9;
            chkJobStep24Hrs.Text = "Job Step Fail 24hrs";
            chkJobStep24Hrs.UseVisualStyleBackColor = true;
            chkJobStep24Hrs.CheckedChanged += ChkJobStep24Hrs_CheckedChanged;
            // 
            // numFailCount7DaysWarning
            // 
            numFailCount7DaysWarning.Enabled = false;
            numFailCount7DaysWarning.Location = new System.Drawing.Point(228, 76);
            numFailCount7DaysWarning.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numFailCount7DaysWarning.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numFailCount7DaysWarning.Name = "numFailCount7DaysWarning";
            numFailCount7DaysWarning.Size = new System.Drawing.Size(100, 27);
            numFailCount7DaysWarning.TabIndex = 7;
            numFailCount7DaysWarning.Value = new decimal(new int[] { 1, 0, 0, 0 });
            // 
            // numFailCount7DaysCritical
            // 
            numFailCount7DaysCritical.Enabled = false;
            numFailCount7DaysCritical.Location = new System.Drawing.Point(402, 76);
            numFailCount7DaysCritical.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numFailCount7DaysCritical.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numFailCount7DaysCritical.Name = "numFailCount7DaysCritical";
            numFailCount7DaysCritical.Size = new System.Drawing.Size(100, 27);
            numFailCount7DaysCritical.TabIndex = 8;
            numFailCount7DaysCritical.Value = new decimal(new int[] { 100, 0, 0, 0 });
            // 
            // chkFailCount7Days
            // 
            chkFailCount7Days.AutoSize = true;
            chkFailCount7Days.Location = new System.Drawing.Point(13, 78);
            chkFailCount7Days.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkFailCount7Days.Name = "chkFailCount7Days";
            chkFailCount7Days.Size = new System.Drawing.Size(144, 24);
            chkFailCount7Days.TabIndex = 6;
            chkFailCount7Days.Text = "Fail Count 7 Days";
            chkFailCount7Days.UseVisualStyleBackColor = true;
            chkFailCount7Days.CheckedChanged += ChkFailCount7Days_CheckedChanged;
            // 
            // numFailCount24HrsWarning
            // 
            numFailCount24HrsWarning.Enabled = false;
            numFailCount24HrsWarning.Location = new System.Drawing.Point(228, 42);
            numFailCount24HrsWarning.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numFailCount24HrsWarning.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numFailCount24HrsWarning.Name = "numFailCount24HrsWarning";
            numFailCount24HrsWarning.Size = new System.Drawing.Size(100, 27);
            numFailCount24HrsWarning.TabIndex = 4;
            numFailCount24HrsWarning.Value = new decimal(new int[] { 1, 0, 0, 0 });
            // 
            // numFailCount24HrsCritical
            // 
            numFailCount24HrsCritical.Enabled = false;
            numFailCount24HrsCritical.Location = new System.Drawing.Point(402, 42);
            numFailCount24HrsCritical.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numFailCount24HrsCritical.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numFailCount24HrsCritical.Name = "numFailCount24HrsCritical";
            numFailCount24HrsCritical.Size = new System.Drawing.Size(100, 27);
            numFailCount24HrsCritical.TabIndex = 5;
            numFailCount24HrsCritical.Value = new decimal(new int[] { 100, 0, 0, 0 });
            // 
            // label13
            // 
            label13.AutoSize = true;
            label13.Location = new System.Drawing.Point(335, 221);
            label13.Name = "label13";
            label13.Size = new System.Drawing.Size(40, 20);
            label13.TabIndex = 49;
            label13.Text = "mins";
            // 
            // label14
            // 
            label14.AutoSize = true;
            label14.Location = new System.Drawing.Point(510, 221);
            label14.Name = "label14";
            label14.Size = new System.Drawing.Size(40, 20);
            label14.TabIndex = 48;
            label14.Text = "mins";
            // 
            // numTimeSinceLastSucceededWarning
            // 
            numTimeSinceLastSucceededWarning.Enabled = false;
            numTimeSinceLastSucceededWarning.Location = new System.Drawing.Point(228, 211);
            numTimeSinceLastSucceededWarning.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numTimeSinceLastSucceededWarning.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numTimeSinceLastSucceededWarning.Name = "numTimeSinceLastSucceededWarning";
            numTimeSinceLastSucceededWarning.Size = new System.Drawing.Size(100, 27);
            numTimeSinceLastSucceededWarning.TabIndex = 19;
            numTimeSinceLastSucceededWarning.Value = new decimal(new int[] { 1440, 0, 0, 0 });
            // 
            // numTimeSinceLastSucceededCritical
            // 
            numTimeSinceLastSucceededCritical.Enabled = false;
            numTimeSinceLastSucceededCritical.Location = new System.Drawing.Point(402, 211);
            numTimeSinceLastSucceededCritical.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numTimeSinceLastSucceededCritical.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numTimeSinceLastSucceededCritical.Name = "numTimeSinceLastSucceededCritical";
            numTimeSinceLastSucceededCritical.Size = new System.Drawing.Size(100, 27);
            numTimeSinceLastSucceededCritical.TabIndex = 20;
            numTimeSinceLastSucceededCritical.Value = new decimal(new int[] { 2880, 0, 0, 0 });
            // 
            // label10
            // 
            label10.AutoSize = true;
            label10.Location = new System.Drawing.Point(335, 184);
            label10.Name = "label10";
            label10.Size = new System.Drawing.Size(40, 20);
            label10.TabIndex = 45;
            label10.Text = "mins";
            // 
            // label8
            // 
            label8.AutoSize = true;
            label8.Location = new System.Drawing.Point(510, 179);
            label8.Name = "label8";
            label8.Size = new System.Drawing.Size(40, 20);
            label8.TabIndex = 44;
            label8.Text = "mins";
            // 
            // chkFailCount24Hrs
            // 
            chkFailCount24Hrs.AutoSize = true;
            chkFailCount24Hrs.Location = new System.Drawing.Point(13, 44);
            chkFailCount24Hrs.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkFailCount24Hrs.Name = "chkFailCount24Hrs";
            chkFailCount24Hrs.Size = new System.Drawing.Size(135, 24);
            chkFailCount24Hrs.TabIndex = 3;
            chkFailCount24Hrs.Text = "Fail Count 24hrs";
            chkFailCount24Hrs.UseVisualStyleBackColor = true;
            chkFailCount24Hrs.CheckedChanged += ChkFailCount24Hrs_CheckedChanged;
            // 
            // chkTimeSinceLastSucceeded
            // 
            chkTimeSinceLastSucceeded.AutoSize = true;
            chkTimeSinceLastSucceeded.Location = new System.Drawing.Point(13, 210);
            chkTimeSinceLastSucceeded.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkTimeSinceLastSucceeded.Name = "chkTimeSinceLastSucceeded";
            chkTimeSinceLastSucceeded.Size = new System.Drawing.Size(209, 24);
            chkTimeSinceLastSucceeded.TabIndex = 18;
            chkTimeSinceLastSucceeded.Text = "Time Since Last Succeeded";
            chkTimeSinceLastSucceeded.UseVisualStyleBackColor = true;
            chkTimeSinceLastSucceeded.CheckedChanged += ChkTimeSinceLastSucceeded_CheckedChanged;
            // 
            // chkTimeSinceLast
            // 
            chkTimeSinceLast.AutoSize = true;
            chkTimeSinceLast.Location = new System.Drawing.Point(13, 179);
            chkTimeSinceLast.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkTimeSinceLast.Name = "chkTimeSinceLast";
            chkTimeSinceLast.Size = new System.Drawing.Size(180, 24);
            chkTimeSinceLast.TabIndex = 15;
            chkTimeSinceLast.Text = "Time Since Last Failure";
            chkTimeSinceLast.UseVisualStyleBackColor = true;
            chkTimeSinceLast.CheckedChanged += ChkTimeSinceLast_CheckedChanged;
            // 
            // label7
            // 
            label7.AutoSize = true;
            label7.Location = new System.Drawing.Point(399, 12);
            label7.Margin = new System.Windows.Forms.Padding(4, 0, 4, 0);
            label7.Name = "label7";
            label7.Size = new System.Drawing.Size(58, 20);
            label7.TabIndex = 20;
            label7.Text = "Critical:";
            // 
            // label9
            // 
            label9.AutoSize = true;
            label9.Location = new System.Drawing.Point(225, 12);
            label9.Margin = new System.Windows.Forms.Padding(4, 0, 4, 0);
            label9.Name = "label9";
            label9.Size = new System.Drawing.Size(67, 20);
            label9.TabIndex = 19;
            label9.Text = "Warning:";
            // 
            // numTimeSinceLastWarning
            // 
            numTimeSinceLastWarning.Enabled = false;
            numTimeSinceLastWarning.Location = new System.Drawing.Point(228, 178);
            numTimeSinceLastWarning.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numTimeSinceLastWarning.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numTimeSinceLastWarning.Name = "numTimeSinceLastWarning";
            numTimeSinceLastWarning.Size = new System.Drawing.Size(100, 27);
            numTimeSinceLastWarning.TabIndex = 16;
            numTimeSinceLastWarning.Value = new decimal(new int[] { 2880, 0, 0, 0 });
            // 
            // numTimeSinceLastCritical
            // 
            numTimeSinceLastCritical.Enabled = false;
            numTimeSinceLastCritical.Location = new System.Drawing.Point(402, 178);
            numTimeSinceLastCritical.Margin = new System.Windows.Forms.Padding(4, 5, 4, 5);
            numTimeSinceLastCritical.Maximum = new decimal(new int[] { int.MaxValue, 0, 0, 0 });
            numTimeSinceLastCritical.Name = "numTimeSinceLastCritical";
            numTimeSinceLastCritical.Size = new System.Drawing.Size(100, 27);
            numTimeSinceLastCritical.TabIndex = 17;
            numTimeSinceLastCritical.Value = new decimal(new int[] { 1440, 0, 0, 0 });
            // 
            // chkInherit
            // 
            chkInherit.AutoSize = true;
            chkInherit.Location = new System.Drawing.Point(24, 15);
            chkInherit.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            chkInherit.Name = "chkInherit";
            chkInherit.Size = new System.Drawing.Size(73, 24);
            chkInherit.TabIndex = 1;
            chkInherit.Text = "Inherit";
            chkInherit.UseVisualStyleBackColor = true;
            chkInherit.CheckedChanged += ChkInherit_CheckedChanged;
            // 
            // bttnUpdate
            // 
            bttnUpdate.Location = new System.Drawing.Point(520, 415);
            bttnUpdate.Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            bttnUpdate.Name = "bttnUpdate";
            bttnUpdate.Size = new System.Drawing.Size(100, 40);
            bttnUpdate.TabIndex = 64;
            bttnUpdate.Text = "Update";
            bttnUpdate.UseVisualStyleBackColor = true;
            bttnUpdate.Click += BttnUpdate_Click;
            // 
            // AgentJobThresholdsConfig
            // 
            AutoScaleDimensions = new System.Drawing.SizeF(8F, 20F);
            AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            ClientSize = new System.Drawing.Size(649, 479);
            Controls.Add(bttnUpdate);
            Controls.Add(chkInherit);
            Controls.Add(pnlThresholds);
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedToolWindow;
            Margin = new System.Windows.Forms.Padding(3, 4, 3, 4);
            Name = "AgentJobThresholdsConfig";
            StartPosition = System.Windows.Forms.FormStartPosition.CenterParent;
            Text = "Agent Job Thresholds";
            Load += AgentJobThresholdsConfig_Load;
            pnlThresholds.ResumeLayout(false);
            pnlThresholds.PerformLayout();
            ((System.ComponentModel.ISupportInitialize)numJobStep7DaysWarning).EndInit();
            ((System.ComponentModel.ISupportInitialize)numJobStep7DaysCritical).EndInit();
            ((System.ComponentModel.ISupportInitialize)numJobStep24HrsWarning).EndInit();
            ((System.ComponentModel.ISupportInitialize)numJobStep24HrsCritical).EndInit();
            ((System.ComponentModel.ISupportInitialize)numFailCount7DaysWarning).EndInit();
            ((System.ComponentModel.ISupportInitialize)numFailCount7DaysCritical).EndInit();
            ((System.ComponentModel.ISupportInitialize)numFailCount24HrsWarning).EndInit();
            ((System.ComponentModel.ISupportInitialize)numFailCount24HrsCritical).EndInit();
            ((System.ComponentModel.ISupportInitialize)numTimeSinceLastSucceededWarning).EndInit();
            ((System.ComponentModel.ISupportInitialize)numTimeSinceLastSucceededCritical).EndInit();
            ((System.ComponentModel.ISupportInitialize)numTimeSinceLastWarning).EndInit();
            ((System.ComponentModel.ISupportInitialize)numTimeSinceLastCritical).EndInit();
            ResumeLayout(false);
            PerformLayout();
        }

        #endregion

        private System.Windows.Forms.Panel pnlThresholds;
        private System.Windows.Forms.CheckBox chkLastFailIsCritical;
        private System.Windows.Forms.CheckBox chkLastFailIsWarning;
        private System.Windows.Forms.NumericUpDown numJobStep7DaysWarning;
        private System.Windows.Forms.NumericUpDown numJobStep7DaysCritical;
        private System.Windows.Forms.CheckBox chkJobStep7Days;
        private System.Windows.Forms.NumericUpDown numJobStep24HrsWarning;
        private System.Windows.Forms.NumericUpDown numJobStep24HrsCritical;
        private System.Windows.Forms.CheckBox chkJobStep24Hrs;
        private System.Windows.Forms.NumericUpDown numFailCount7DaysWarning;
        private System.Windows.Forms.NumericUpDown numFailCount7DaysCritical;
        private System.Windows.Forms.CheckBox chkFailCount7Days;
        private System.Windows.Forms.NumericUpDown numFailCount24HrsWarning;
        private System.Windows.Forms.NumericUpDown numFailCount24HrsCritical;
        private System.Windows.Forms.Label label13;
        private System.Windows.Forms.Label label14;
        private System.Windows.Forms.NumericUpDown numTimeSinceLastSucceededWarning;
        private System.Windows.Forms.NumericUpDown numTimeSinceLastSucceededCritical;
        private System.Windows.Forms.Label label10;
        private System.Windows.Forms.Label label8;
        private System.Windows.Forms.CheckBox chkFailCount24Hrs;
        private System.Windows.Forms.CheckBox chkTimeSinceLastSucceeded;
        private System.Windows.Forms.CheckBox chkTimeSinceLast;
        private System.Windows.Forms.Label label7;
        private System.Windows.Forms.Label label9;
        private System.Windows.Forms.NumericUpDown numTimeSinceLastWarning;
        private System.Windows.Forms.NumericUpDown numTimeSinceLastCritical;
        private System.Windows.Forms.CheckBox chkInherit;
        private System.Windows.Forms.Button bttnUpdate;
        private System.Windows.Forms.CheckBox chkAgentIsRunningCheck;
        private System.Windows.Forms.CheckBox chkIgnoreCancelled;
    }
}