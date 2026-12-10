using System.IO;
using System.Text;

namespace WindowsUpgradeTool.Core
{
    /// <summary>The whole lines added to a log another program is writing, from <see cref="Offset"/> on; a partial last line waits for the rest.</summary>
    public sealed class LogTail
    {
        private readonly StringBuilder _partial = new StringBuilder();

        public LogTail(string file, long offset = 0)
        {
            File = file;
            Offset = offset;
        }

        public string File { get; }
        public long Offset { get; private set; }

        public string[] Read()
        {
            using (var stream = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                // Shorter than before: started again.
                if (stream.Length < Offset)
                {
                    Offset = 0;
                    _partial.Clear();
                }
                stream.Seek(Offset, SeekOrigin.Begin);
                var bytes = new byte[stream.Length - Offset];
                int read = stream.Read(bytes, 0, bytes.Length);
                _partial.Append(Encoding.UTF8.GetString(bytes, 0, read));
                Offset += read;
            }
            var text = _partial.ToString();
            int end = text.LastIndexOf('\n');
            if (end < 0) return new string[0];
            _partial.Remove(0, end + 1);
            return text.Substring(0, end).Replace("\r", "").Split('\n');
        }
    }
}
