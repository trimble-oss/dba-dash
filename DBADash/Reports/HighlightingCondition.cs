using DBADashSharedGUI;
using Newtonsoft.Json;
using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DBADash.Reports
{
    /// <summary>
    /// The condition of a highlighting rule, without the formatting - shared by the GUI's grids (CellHighlightingRule) and emailed reports
    /// (<see cref="ReportHighlightingRule"/>), so a cell is highlighted the same in both.
    /// </summary>
    [Serializable]
    public abstract class HighlightingCondition
    {
        /// <summary>If the condition is met for the value.  False for a value it can't be compared with</summary>
        public bool IsMet(object value)
        {
            try
            {
                return CheckCondition(value);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>A rule's value as a number or date, read in <see cref="ValueCulture"/></summary>
        private readonly record struct ParsedValue(bool IsNumeric, decimal Number, bool IsDateTime, DateTime DateTime);

        private ParsedValue? parsed1;
        private ParsedValue? parsed2;
        private ParsedValue Parsed1 => parsed1 ??= Parse(value1String);
        private ParsedValue Parsed2 => parsed2 ??= Parse(value2String);

        /// <summary>The culture a number or date in the rule's values was written in: the user's, unless the rule says where it came from</summary>
        protected virtual CultureInfo ValueCulture => CultureInfo.CurrentCulture;

        /// <summary>Reads the values again, after <see cref="ValueCulture"/> changes</summary>
        protected void ResetParsedValues()
        {
            parsed1 = null;
            parsed2 = null;
        }

        private ParsedValue Parse(string value)
        {
            var isNumeric = decimal.TryParse(value, NumberStyles.Number, ValueCulture, out var number);
            var isDateTime = DateTime.TryParse(value, ValueCulture, DateTimeStyles.None, out var dateTime);
            return new ParsedValue(isNumeric, number, isDateTime, dateTime);
        }

        /// <summary>
        /// Value associated with the condition.  Used for all conditions except IsNull, IsNotNull, and All.
        /// </summary>
        public string Value1
        {
            get => ShouldValue1BeNull ? null : value1String;
            set
            {
                value1String = value;
                parsed1 = null;
                regexTimedOut = false;
            }
        }

        /// <summary>
        /// Used for Between condition only
        /// </summary>
        public string Value2
        {
            get => ShouldValue2BeNull ? null : value2String;
            set
            {
                value2String = value;
                parsed2 = null;
            }
        }

        /// <summary>
        /// Option for case sensitive string comparision.  Default is false.
        /// </summary>
        public bool CaseSensitive { get; set; }

        private StringComparison StringComparison => CaseSensitive ? StringComparison.InvariantCulture : StringComparison.InvariantCultureIgnoreCase;
        private RegexOptions RegexOpt => CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;

        private string value1String;
        private string value2String;

        private bool ShouldValue1BeNull => ConditionType is ConditionTypes.IsNull or ConditionTypes.IsNotNull or ConditionTypes.All;

        private bool ShouldValue2BeNull => ConditionType != ConditionTypes.Between;

        [JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
        public enum ConditionTypes
        {
            Equals,
            GreaterThan,
            GreaterThanOrEqual,
            LessThan,
            LessThanOrEqual,
            Between,
            BeginsWith, /* string only */
            EndsWith, /* string only */
            Contains, /* string only */
            NotContains, /* string only */
            Like, /* string only */
            NotLike, /* string only */
            IsNull,
            IsNotNull,
            All
        }

        [JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
        public ConditionTypes ConditionType { get; set; }

        [JsonIgnore]
        public string RuleDescription => $"{ConditionType} {Value1} {Value2}";

        /// <summary>
        /// Basic validation of the rule.
        /// </summary>
        /// <returns></returns>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public bool RuleIsValid()
        {
            // Check that values are valid for the condition type
            switch (ConditionType)
            {
                case ConditionTypes.IsNull:
                case ConditionTypes.IsNotNull:
                case ConditionTypes.All:
                    return true;

                case ConditionTypes.BeginsWith:
                case ConditionTypes.EndsWith:
                case ConditionTypes.Contains:
                case ConditionTypes.NotContains:
                case ConditionTypes.Like:
                case ConditionTypes.NotLike:
                case ConditionTypes.Equals:
                case ConditionTypes.GreaterThan:
                case ConditionTypes.GreaterThanOrEqual:
                case ConditionTypes.LessThan:
                case ConditionTypes.LessThanOrEqual:
                    return Value1 != null;

                case ConditionTypes.Between:
                    return Value1 != null && Value2 != null && (string.Compare(Value2, Value1, StringComparison) > 0 || Parsed1.IsDateTime && Parsed2.IsDateTime && Parsed2.DateTime > Parsed1.DateTime || Parsed2.IsNumeric && Parsed1.IsNumeric && Parsed2.Number > Parsed1.Number);

                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        /// <summary>
        /// Evaluates if the condition is met for the given value.
        /// </summary>
        /// <param name="value">The value to check the condition for.</param>
        /// <returns>True if the condition is met, otherwise false.</returns>
        private bool CheckCondition(object value)
        {
            switch (ConditionType)
            {
                case ConditionTypes.IsNull:
                    return value.DBNullToNull() == null;

                case ConditionTypes.IsNotNull:
                    return value.DBNullToNull() != null;

                case ConditionTypes.All:
                    return true;

                case ConditionTypes.BeginsWith:
                case ConditionTypes.EndsWith:
                case ConditionTypes.Contains:
                case ConditionTypes.NotContains:
                case ConditionTypes.Like:
                case ConditionTypes.NotLike:
                    // string only conditions
                    return CheckConditionString(value.DBNullToNull()?.ToString());

                case ConditionTypes.Equals:
                case ConditionTypes.GreaterThan:
                case ConditionTypes.GreaterThanOrEqual:
                case ConditionTypes.LessThan:
                case ConditionTypes.LessThanOrEqual:
                case ConditionTypes.Between:
                default:
                    if (Parsed1.IsNumeric && TryGetNumber(value, out var cellValueDecimal))
                    {
                        // Do a numeric comparision is cell is numeric and condition is numeric
                        return CheckConditionNumeric(cellValueDecimal);
                    }
                    else if (value is DateTime && Parsed1.IsDateTime)
                    {
                        // Do a date comparision is cell is date and condition is date
                        if (value is DateTime cellValueDateTime)
                        {
                            return CheckConditionDateTime(cellValueDateTime);
                        }

                        return false;
                    }
                    else
                    {
                        // Default to string comparision
                        return CheckConditionString(value.DBNullToNull()?.ToString());
                    }
            }
        }

        /// <summary>How long a Like rule's pattern can take for one cell.  A pattern such as ^(a+)+$ could otherwise take forever</summary>
        public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

        /// <summary>Set when the pattern takes too long, so it isn't tried again for every row</summary>
        private bool regexTimedOut;

        /// <summary>If the Like pattern matches, or null when it can't be used: it isn't valid, or it took too long once</summary>
        private bool? IsMatch(string cellValue)
        {
            if (regexTimedOut) return null;
            try
            {
                return Regex.IsMatch(cellValue, Value1, RegexOpt, RegexTimeout);
            }
            catch (RegexMatchTimeoutException)
            {
                regexTimedOut = true;
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        /// <summary>The number in a cell.  Read from the value rather than its text, which depends on the culture</summary>
        private static bool TryGetNumber(object value, out decimal number)
        {
            number = 0;
            if (value == null || !value.GetType().IsNumericType()) return false;
            try
            {
                number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        /// <summary>
        /// Evaluates if the condition is met for the given value that is DateTime.
        /// </summary>
        /// <param name="cellValue">The value to check the condition for.</param>
        /// <returns>True if the condition is met, otherwise false.</returns>
        private bool CheckConditionDateTime(DateTime cellValue)
        {
            return ConditionType switch
            {
                ConditionTypes.Equals => cellValue == Parsed1.DateTime,
                ConditionTypes.GreaterThan => cellValue > Parsed1.DateTime,
                ConditionTypes.GreaterThanOrEqual => cellValue >= Parsed1.DateTime,
                ConditionTypes.LessThan => cellValue < Parsed1.DateTime,
                ConditionTypes.LessThanOrEqual => cellValue <= Parsed1.DateTime,
                ConditionTypes.Between => cellValue >= Parsed1.DateTime && cellValue <= Parsed2.DateTime,
                _ => false
            };
        }

        /// <summary>
        /// Evaluates if the condition is met for the given value that is a number.
        /// </summary>
        /// <param name="cellValue">The value to check the condition for.</param>
        /// <returns>True if the condition is met, otherwise false.</returns>

        private bool CheckConditionNumeric(decimal cellValue)
        {
            return ConditionType switch
            {
                ConditionTypes.Equals => cellValue == Parsed1.Number,
                ConditionTypes.GreaterThan => cellValue > Parsed1.Number,
                ConditionTypes.GreaterThanOrEqual => cellValue >= Parsed1.Number,
                ConditionTypes.LessThan => cellValue < Parsed1.Number,
                ConditionTypes.LessThanOrEqual => cellValue <= Parsed1.Number,
                ConditionTypes.Between => cellValue >= Parsed1.Number && cellValue <= Parsed2.Number,
                _ => false
            };
        }

        /// <summary>
        /// Evaluates if the condition is met for the given value that is a string or other object without special handling.
        /// </summary>
        /// <param name="cellValue">The value to check the condition for.</param>
        /// <returns>True if the condition is met, otherwise false.</returns>
        private bool CheckConditionString(string cellValue)
        {
            if (Value1 == null || cellValue == null) return false;
            return ConditionType switch
            {
                ConditionTypes.Equals => cellValue.Equals(Value1, StringComparison),
                ConditionTypes.BeginsWith => cellValue.StartsWith(Value1, StringComparison),
                ConditionTypes.EndsWith => cellValue.EndsWith(Value1, StringComparison),
                ConditionTypes.Contains => CaseSensitive ? cellValue.Contains(Value1) : cellValue.ToLower().Contains(Value1.ToLower()),
                ConditionTypes.NotContains => !(CaseSensitive ? cellValue.Contains(Value1) : cellValue.ToLower().Contains(Value1.ToLower())),
                ConditionTypes.Like => IsMatch(cellValue) == true,
                ConditionTypes.NotLike => IsMatch(cellValue) == false,
                ConditionTypes.GreaterThan => string.Compare(cellValue, Value1, StringComparison) > 0,
                ConditionTypes.GreaterThanOrEqual => string.Compare(cellValue, Value1, StringComparison) >= 0,
                ConditionTypes.LessThan => string.Compare(cellValue, Value1, StringComparison) < 0,
                ConditionTypes.LessThanOrEqual => string.Compare(cellValue, Value1, StringComparison) <= 0,
                ConditionTypes.Between =>
                    Value2 != null &&
                    string.Compare(cellValue, Value1, StringComparison) >= 0 &&
                    string.Compare(cellValue, Value2, StringComparison) <= 0,
                _ => false
            };
        }
    }
}
