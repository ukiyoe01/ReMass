using System;
using System.IO;
using System.Reflection;
using ModLoader;
using UnityEngine;

namespace ReMass
{
    public class Main : Mod
    {
        public override string ModNameID => "ReMass";
        public override string DisplayName => "ReMass";
        public override string Author => "01";
        public override string MinimumGameVersionNecessary => "1.5.10.2";
        public override string ModVersion => "v1.0.1";
        public override string Description => "Floating window for retuning the selected part's mass.";
        public override string IconLink => "";

        public override void Load()
        {
            AppDomain.CurrentDomain.AssemblyResolve += ResolveDependency;
            Debug.Log("[ReMass] " + ModVersion + " loaded. Mass editor window is in the build scene (top-right).");
            ReMassWindow.Ensure();
        }

        static Assembly ResolveDependency(object sender, ResolveEventArgs args)
        {
            try
            {
                var name = new AssemblyName(args.Name);
                if (name.Name != "PartId")
                    return null;

                string appRoot = FindGameAppRootPath();
                if (string.IsNullOrEmpty(appRoot))
                    return null;

                string path = Path.Combine(appRoot, "Mods", "PartId", "PartId.dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            }
            catch
            {
                return null;
            }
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
