using System;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace ReMass
{
    static class PartIdBridge
    {
        static Assembly coreAssembly;
        static Type apiType;
        static bool warnedMissing;

        // Cheap check for whether PartId is loadable, for UI that needs to warn when it isn't.
        // Reuses LoadApi's caching: once PartId is found this returns instantly; while it is
        // missing it re-checks (no logging spam, thanks to the warnedMissing guard).
        public static bool IsAvailable()
        {
            return LoadApi();
        }

        public static bool Ensure()
        {
            if (!LoadApi())
                return false;

            try
            {
                apiType.GetMethod("Ensure", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
                return true;
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] PartId.Ensure failed: " + ex);
                return false;
            }
        }

        public static bool EnsureBlueprintPids(bool force)
        {
            if (!LoadApi())
                return false;

            try
            {
                MethodInfo method = apiType.GetMethod(
                    "EnsureBlueprintPids",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(bool) },
                    null);

                object result = method?.Invoke(null, new object[] { force });
                return result is bool ok && ok;
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] PartId.EnsureBlueprintPids failed: " + ex);
                return false;
            }
        }

        public static bool TryGetPidForPart(object part, out string pid, out string partKey)
        {
            pid = null;
            partKey = null;
            if (!LoadApi())
                return false;

            try
            {
                MethodInfo method = apiType.GetMethod(
                    "TryGetPidForPart",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(object), typeof(string).MakeByRefType(), typeof(string).MakeByRefType() },
                    null);

                object[] args = { part, null, null };
                object result = method?.Invoke(null, args);
                pid = args[1] as string;
                partKey = args[2] as string;
                return result is bool ok && ok;
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] PartId.TryGetPidForPart failed: " + ex);
                return false;
            }
        }

        public static bool SetDouble(string pid, string owner, string key, double value)
        {
            if (!LoadApi())
                return false;

            try
            {
                MethodInfo method = apiType.GetMethod(
                    "SetDouble",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(string), typeof(string), typeof(string), typeof(double) },
                    null);

                object result = method?.Invoke(null, new object[] { pid, owner, key, value });
                return result is bool ok && ok;
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] PartId.SetDouble failed: " + ex);
                return false;
            }
        }

        public static bool TryGetDouble(object part, string owner, string key, out double value)
        {
            value = 0d;
            if (!LoadApi())
                return false;

            try
            {
                MethodInfo method = apiType.GetMethod(
                    "TryGetDouble",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(object), typeof(string), typeof(string), typeof(double).MakeByRefType() },
                    null);

                object[] args = { part, owner, key, 0d };
                object result = method?.Invoke(null, args);
                if (args[3] is double mass)
                    value = mass;

                return result is bool ok && ok;
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] PartId.TryGetDouble failed: " + ex);
                return false;
            }
        }

        static bool LoadApi()
        {
            if (apiType != null)
                return true;

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name == "PartId")
                {
                    coreAssembly = assembly;
                    apiType = coreAssembly.GetType("PartId.PartIdApi", false);
                    if (apiType != null)
                        return true;
                }
            }

            string path = GetCoreDllPath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                if (!warnedMissing)
                {
                    warnedMissing = true;
                    Debug.Log("[ReMass] PartId.dll not found. Expected dependency at Mods/PartId/PartId.dll.");
                }
                return false;
            }

            try
            {
                coreAssembly = Assembly.LoadFrom(path);
                apiType = coreAssembly.GetType("PartId.PartIdApi", false);
                if (apiType == null)
                {
                    Debug.Log("[ReMass] PartId.PartIdApi type was not found in dependency DLL.");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] Load PartId.dll failed: " + ex);
                return false;
            }
        }

        static string GetCoreDllPath()
        {
            string appRoot = FindGameAppRootPath();
            return string.IsNullOrEmpty(appRoot)
                ? null
                : Path.Combine(appRoot, "Mods", "PartId", "PartId.dll");
        }

        static string FindGameAppRootPath()
        {
            try
            {
                DirectoryInfo dir = new DirectoryInfo(Application.dataPath);
                while (dir != null)
                {
                    if (Directory.Exists(Path.Combine(dir.FullName, "Mods")) ||
                        dir.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                        return dir.FullName;

                    dir = dir.Parent;
                }
            }
            catch
            {
            }

            return null;
        }
    }
}
