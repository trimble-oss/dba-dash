using DBADash.Alert;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing.Design;
using System.Linq;
using System.Windows.Forms;
using System.Windows.Forms.Design;

namespace DBADashGUI.DBADashAlerts
{
    /// <summary>
    /// Dropdown for a channel's notification channel groups in the PropertyGrid: a tick list of the groups.
    /// Closing the dropdown keeps the ticked groups and Escape cancels.  With nothing ticked it's the default group.
    /// </summary>
    public class NotificationChannelGroupsEditor : UITypeEditor
    {
        private const int MaxVisibleItems = 12;

        public override UITypeEditorEditStyle GetEditStyle(ITypeDescriptorContext context) => UITypeEditorEditStyle.DropDown;

        public override bool IsDropDownResizable => true;

        public override object EditValue(ITypeDescriptorContext context, IServiceProvider provider, object value)
        {
            if (provider?.GetService(typeof(IWindowsFormsEditorService)) is not IWindowsFormsEditorService editorService) return value;

            List<NotificationChannelGroup> groups;
            try
            {
                NotificationChannelGroupConverter.Invalidate(); // Include groups other users have added
                groups = NotificationChannelGroupConverter.Groups;
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
                return value;
            }

            using var list = new GroupList { BorderStyle = BorderStyle.None, CheckOnClick = true, IntegralHeight = true };
            var current = (value as IEnumerable<int> ?? Enumerable.Empty<int>()).ToHashSet();
            foreach (var group in groups)
            {
                list.Items.Add(group, current.Contains(group.GroupID));
            }
            // The item height depends on the font, which the list only gets from the grid once it's shown
            if (editorService is Control grid) list.Font = grid.Font;
            list.CreateControl();
            list.Height = list.GetItemHeight(0) * Math.Min(list.Items.Count, MaxVisibleItems) + 4;

            editorService.DropDownControl(list);

            if (list.IsCancelled) return value;
            var selected = list.CheckedItems.Cast<NotificationChannelGroup>().Select(g => g.GroupID).OrderBy(id => id).ToArray();
            if (selected.Length == 0) selected = new[] { NotificationChannelBase.DefaultGroupID };
            return current.SetEquals(selected) ? value : selected;
        }

        /// <summary>The dropdown closes the same way for Escape and for clicking away, so the key is noted here</summary>
        private sealed class GroupList : CheckedListBox
        {
            public bool IsCancelled { get; private set; }

            protected override bool ProcessDialogKey(Keys keyData)
            {
                if (keyData == Keys.Escape) IsCancelled = true;
                return base.ProcessDialogKey(keyData);
            }
        }
    }
}
