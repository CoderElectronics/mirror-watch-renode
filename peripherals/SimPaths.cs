//
// Relative paths in the platform file are relative to the project root. Renode's own working
// directory is inside the app bundle, so resolve them explicitly: MIRROR_SIM_ROOT (set by the
// justfile) first, then the directory Renode was launched from.
//
using System;
using System.IO;

namespace Antmicro.Renode.Peripherals.Mirror
{
    public static class SimPaths
    {
        public static string Resolve(string path)
        {
            if(string.IsNullOrEmpty(path) || Path.IsPathRooted(path))
            {
                return path;
            }
            var root = Environment.GetEnvironmentVariable("MIRROR_SIM_ROOT");
            if(string.IsNullOrEmpty(root))
            {
                root = Environment.GetEnvironmentVariable("PWD");
            }
            return string.IsNullOrEmpty(root) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(root, path));
        }
    }
}
