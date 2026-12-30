using System;
using System.Data;

namespace DBADashGUI
{
    public static class SqlDbTypeExtensions
    {
        public static Type ToClrType(this SqlDbType sqlDbType)
        {
            return sqlDbType switch
            {
                SqlDbType.BigInt => typeof(long),
                SqlDbType.Binary => typeof(byte[]),
                SqlDbType.Bit => typeof(bool),
                SqlDbType.Char => typeof(string),
                SqlDbType.Date => typeof(DateTime),
                SqlDbType.DateTime => typeof(DateTime),
                SqlDbType.DateTime2 => typeof(DateTime),
                SqlDbType.DateTimeOffset => typeof(DateTimeOffset),
                SqlDbType.Decimal => typeof(decimal),
                SqlDbType.Float => typeof(double),
                SqlDbType.Image => typeof(byte[]),
                SqlDbType.Int => typeof(int),
                SqlDbType.Money => typeof(decimal),
                SqlDbType.NChar => typeof(string),
                SqlDbType.NText => typeof(string),
                SqlDbType.NVarChar => typeof(string),
                SqlDbType.Real => typeof(float),
                SqlDbType.SmallDateTime => typeof(DateTime),
                SqlDbType.SmallInt => typeof(short),
                SqlDbType.SmallMoney => typeof(decimal),
                SqlDbType.Structured => typeof(DataTable),
                SqlDbType.Text => typeof(string),
                SqlDbType.Time => typeof(TimeSpan),
                SqlDbType.Timestamp => typeof(byte[]),
                SqlDbType.TinyInt => typeof(byte),
                SqlDbType.Udt => typeof(object), // User-defined type; you might need a more specific mapping here.
                SqlDbType.UniqueIdentifier => typeof(Guid),
                SqlDbType.VarBinary => typeof(byte[]),
                SqlDbType.VarChar => typeof(string),
                SqlDbType.Variant => typeof(object),
                SqlDbType.Xml => typeof(string), // For XML data, string is a common choice, but you might want to use XmlDocument or XDocument in some cases.
                _ => throw new ArgumentOutOfRangeException(nameof(sqlDbType), $"Unsupported SqlDbType: {sqlDbType}")
            };
        }
    }
}
