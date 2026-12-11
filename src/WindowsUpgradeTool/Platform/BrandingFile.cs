using System;
using System.IO;
using System.Runtime.Serialization;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>branding.json beside the running tool, and its way to every copy of the tool.</summary>
    internal static class BrandingFile
    {
        public static string Beside(string folder) => Path.Combine(folder, Branding.FileName);
        private static string Own => Beside(Path.GetDirectoryName(Paths.RunningExe));

        /// <summary>Sets <see cref="Branding.Current"/>. Returns why the file can't be used; the tool then looks as it does without one.</summary>
        public static string Load()
        {
            Branding.Current = new Branding();
            if (!File.Exists(Own)) return null;
            var problem = Read(Own, out var branding);
            if (problem == null) Branding.Current = branding;
            return problem;
        }

        /// <summary>A branding file, this tool's or one to import: its size first, then each field. Returns what's wrong with it, or null.</summary>
        public static string Read(string path, out Branding branding)
        {
            branding = null;
            try
            {
                var file = new FileInfo(path);
                if (file.Length > Branding.MaxFileBytes) return $"The file is too large for branding ({Branding.MaxFileBytes / 1024} KB at most).";
                branding = Json.ReadFile<Branding>(file.FullName) ?? new Branding();
                return branding.Problem();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidCastException
                                       || ex is System.Xml.XmlException)
            {
                return "It isn't a branding file: " + ex.Message;
            }
        }

        /// <summary>Writes it beside the tool; nothing to keep removes the file.</summary>
        public static void Save(Branding branding)
        {
            if (branding.IsDefault) Fs.DeleteFileIfExists(Own);
            else Json.WriteFileAtomic(Own, branding);
            Branding.Current = branding;
        }

        /// <summary>With a copy of the tool goes its branding; without one, the copy's old branding goes.</summary>
        public static void CopyTo(string folder)
        {
            var target = Beside(folder);
            if (Fs.SamePath(Own, target)) return;
            if (File.Exists(Own)) File.Copy(Own, target, true);
            else Fs.DeleteFileIfExists(target);
        }
    }
}
