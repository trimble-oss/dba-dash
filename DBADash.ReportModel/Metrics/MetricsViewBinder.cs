using Newtonsoft.Json.Serialization;
using System;
using System.Reflection;

namespace DBADashGUI
{
    /// <summary>
    /// Saves the metric types in a saved view as though they were still in the Windows app's own assembly, and finds them where they are now.
    /// A saved view names the assembly of each type, so without this the views already in the repository wouldn't load, and one
    /// saved here wouldn't load in an older version of the app sharing the repository.
    /// </summary>
    public sealed class MetricsViewBinder : DefaultSerializationBinder
    {
        private static readonly Assembly ModelAssembly = typeof(CPUMetric).Assembly;

        /// <summary>The Windows app's assembly (DBADash.exe), where the types were</summary>
        private const string AppAssemblyName = "DBADash";

        public override void BindToName(Type serializedType, out string assemblyName, out string typeName)
        {
            base.BindToName(serializedType, out assemblyName, out typeName);
            if (serializedType.Assembly == ModelAssembly) assemblyName = AppAssemblyName;
        }

        public override Type BindToType(string assemblyName, string typeName) =>
            (assemblyName == AppAssemblyName ? ModelAssembly.GetType(typeName) : null) ?? base.BindToType(assemblyName, typeName);
    }
}
