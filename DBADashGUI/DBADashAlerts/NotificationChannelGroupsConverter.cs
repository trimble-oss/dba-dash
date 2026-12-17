using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

namespace DBADashGUI.DBADashAlerts
{
    /// <summary>
    /// TypeConverter that shows a channel's notification channel groups by name in the PropertyGrid.
    /// Groups are chosen from the dropdown (NotificationChannelGroupsEditor), not typed, so it only converts to text.
    /// </summary>
    public class NotificationChannelGroupsConverter : TypeConverter
    {
        public override object ConvertTo(ITypeDescriptorContext context, CultureInfo culture, object value, Type destinationType)
        {
            if (destinationType == typeof(string) && value is IEnumerable<int> groupIDs)
            {
                return Describe(groupIDs, NotificationChannelGroupConverter.Groups);
            }
            return base.ConvertTo(context, culture, value, destinationType);
        }

        internal static string Describe(IEnumerable<int> groupIDs, IReadOnlyCollection<NotificationChannelGroup> groups)
            => string.Join(", ", groupIDs
                .Select(id => groups.FirstOrDefault(g => g.GroupID == id)?.GroupName ?? $"(Unknown group {id})")
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase));

        public override bool CanConvertFrom(ITypeDescriptorContext context, Type sourceType) => false;
    }
}
