using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;

namespace DBADashGUI.CustomReports
{
    public class Picker
    {
        public string ParameterName { get; set; }

        public string Name { get; set; }

        /// <summary>
        /// Optional icon shown next to the picker on the toolbar (when <see cref="MenuBar"/> is set).  Not persisted -
        /// intended for code-defined pickers on system reports.
        /// </summary>
        [JsonIgnore]
        public ReportIcon Icon { get; set; }

        /// <summary>
        /// Optional tooltip for the picker - what it changes.  Not persisted - intended for code-defined pickers on system
        /// reports, as <see cref="Icon"/>.
        /// </summary>
        [JsonIgnore]
        public string Description { get; set; }

        public virtual Dictionary<object, string> PickerItems { get; set; }

        public object DefaultValue { get; set; }

        private bool _IsText;

        public bool MenuBar { get; set; }

        public bool MultiSelect { get; set; }

        public bool IsText
        {
            get => _IsText;
            set
            {
                _IsText = value;
                if (IsText)
                {
                    PickerItems = null;
                }
            }
        }

        public Type DataType { get; set; } = typeof(string);

        public static Picker CreateTopPicker(bool menuBar=false)
        {
            return new Picker()
            {
                ParameterName = "@Top",
                Name = "Top",
                DefaultValue = "1000",
                PickerItems = new Dictionary<object, string>()
                    {
                        {"10", "10"},
                        {"20", "20"},
                        {"50", "50"},
                        {"100", "100"},
                        {"200", "200"},
                        {"500", "500"},
                        {"1000", "1000"},
                        {"2000", "2000"},
                        {"5000", "5000"},
                        {"10000", "10000"}
                    },
                MenuBar = menuBar
            };
        }

        public static Picker CreateBooleanPicker(string paramName, string name, bool defaultValue = true, string trueString = "Yes", string falseString = "No", bool menuBar=false, ReportIcon icon = ReportIcon.None)
        {
            return new Picker()
            {
                ParameterName = paramName,
                Name = name,
                DefaultValue = defaultValue,
                DataType = typeof(bool),
                PickerItems = new Dictionary<object, string>()
                    {
                        {true, trueString},
                        {false, falseString}
                    },
                MenuBar = menuBar,
                Icon = icon
            };
        }
    }

    public class DBPicker : Picker
    {
        public string StoredProcedureName { get; set; }
        public string ValueColumn { get; set; } = "Value";
        public string DisplayColumn { get; set; } = "Display";

        private Dictionary<object, string> _pickerItems;

        /// <summary>The list the procedure returned, or null until <see cref="Load"/> has run it</summary>
        [JsonIgnore]
        public override Dictionary<object, string> PickerItems => _pickerItems;

        /// <summary>
        /// Runs the procedure for the list, unless it has been run already.  The connection is the caller's, so the procedure runs as
        /// whoever is using the report.  A failure becomes the list's one item, as it is a problem with the picker rather than the report.
        /// </summary>
        public Dictionary<object, string> Load(string connectionString)
        {
            try
            {
                _pickerItems ??= GetPickerItems(connectionString);
            }
            catch (Exception ex)
            {
                _pickerItems = new Dictionary<object, string> { { "", "Error loading list:" + ex.Message } };
            }

            return _pickerItems;
        }

        private Dictionary<object, string> GetPickerItems(string connectionString)
        {
            using var cn = new SqlConnection(connectionString);
            using var cmd = new SqlCommand(StoredProcedureName, cn) { CommandType = CommandType.StoredProcedure };
            cn.Open();
            using var rdr = cmd.ExecuteReader();
            var items = new Dictionary<object, string>();
            while (rdr.Read())
            {
                items.TryAdd(rdr[ValueColumn], rdr[DisplayColumn].ToString()); // Ignore duplicate keys
            }
            return items;
        }
    }
}
