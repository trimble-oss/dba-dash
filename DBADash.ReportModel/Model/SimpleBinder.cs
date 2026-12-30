using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// Saves the types in a report's metadata by class name alone, and finds them again by it.  A saved report therefore doesn't say
    /// which assembly its types were in, and still loads when they move.  Only the types reports are made of can be loaded: what is saved
    /// can be changed by anyone who can edit a report, and must not be able to create anything else in the app of whoever opens it.
    /// </summary>
    public class SimpleBinder : DefaultSerializationBinder
    {
        /// <summary>
        /// Where a class name is looked for, in this order.  The report types' own namespace first, then the charts', which are in the
        /// assembly shared with the service, then the ones metric state lives in.
        /// </summary>
        private static readonly string[] Namespaces = { "DBADashGUI.CustomReports", "DBADashGUI.Charts", "DBADashGUI", "DBADashGUI.Performance", "DBADashGUI.SavedView" };

        private static volatile IReadOnlyList<Assembly> assemblies = new[] { typeof(SimpleBinder).Assembly, typeof(Charts.ChartConfigurationBase).Assembly };

        /// <summary>Also look for types in a front end's assembly - for the links that only it has.</summary>
        public static void AddAssembly(Assembly assembly)
        {
            if (!assemblies.Contains(assembly)) assemblies = assemblies.Append(assembly).ToArray();
        }

        public override void BindToName(Type serializedType, out string assemblyName, out string typeName)
        {
            assemblyName = null; // Ignore the assembly name
            typeName = serializedType.Name; // Use only the class name without namespace
        }

        public override Type BindToType(string assemblyName, string typeName)
        {
            // As given first, in case it has its namespace
            return (string.IsNullOrWhiteSpace(typeName) ? null : Find(typeName) ?? Namespaces.Select(ns => Find($"{ns}.{typeName}")).FirstOrDefault(t => t != null))
                   ?? throw new JsonSerializationException($"'{typeName}' isn't a type a report can have.");
        }

        private static Type Find(string fullName) => assemblies.Select(a => a.GetType(fullName)).FirstOrDefault(t => t != null);
    }
}
