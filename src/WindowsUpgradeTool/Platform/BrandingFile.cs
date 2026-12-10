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
            try
            {
                var file = new FileInfo(Own);
                if (!file.Exists) return null;
                if (file.Length > Branding.MaxFileBytes) return $"{Branding.FileName} is too large.";
                var branding = Json.ReadFile<Branding>(file.FullName) ?? new Branding();
                var problem = branding.Problem();
                if (problem == null) Branding.Current = branding;
                return problem;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidCastException)
            {
                return ex.Message;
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
