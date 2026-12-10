using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>Microsoft Update Catalog over plain HTTPS: search page plus the download dialog that holds the file links.</summary>
    internal sealed class CatalogClient
    {
        private const string BaseUrl = "https://www.catalog.update.microsoft.com/";
        private readonly Logger _log;

        public CatalogClient(Logger log) => _log = log;

        public List<CatalogEntry> Search(string query)
        {
            _log.Detail("Catalog search: " + query);
            var entries = CatalogParser.ParseSearch(Get(BaseUrl + "Search.aspx?q=" + Uri.EscapeDataString(query)));
            _log.Detail($"Catalog returned {entries.Count} rows");
            return entries;
        }

        /// <summary>The update's Description from its details page: how Microsoft tells Windows 10's two Dynamic Updates apart.</summary>
        public string Description(CatalogEntry entry) =>
            CatalogParser.ParseDescription(Get(BaseUrl + "ScopedViewInline.aspx?updateid=" + Uri.EscapeDataString(entry.UpdateId)));

        public List<string> DownloadUrls(CatalogEntry entry)
        {
            var html = Post(BaseUrl + "DownloadDialog.aspx", CatalogParser.DownloadRequestBody(entry.UpdateId));
            var urls = CatalogParser.ParseDownloadUrls(html);
            if (urls.Count == 0) throw new ToolException($"The Catalog returned no download link for {entry.Title}.");
            return urls;
        }

        /// <summary>The UBR a cumulative update brings <paramref name="build"/> to, from its support page; 0 when the page is unreachable or silent.</summary>
        public int OsBuild(string kb, int build = Thresholds.TargetBuild)
        {
            try
            {
                return Parsers.OsBuildFromKbPage(Get("https://support.microsoft.com/help/" + kb), build);
            }
            catch (WebException ex)
            {
                _log.Detail($"KB{kb} support page unreachable: {ex.Message}");
                return 0;
            }
        }

        public void Download(string url, string destination)
        {
            var partial = destination + ".partial";
            // Finished downloads stay for the next build; Transfer removes a partial one on cancel or failure.
            Transfer.Download(url, partial, "  " + Path.GetFileName(destination), _log);
            var expected = UpdatePicker.Sha1FromFileName(Path.GetFileName(destination));
            if (expected != null)
            {
                var actual = Fs.Sha1(partial);
                if (actual != expected)
                {
                    File.Delete(partial);
                    throw new ToolException($"{Path.GetFileName(destination)} arrived damaged (SHA-1 {actual}, its name says {expected}). Run the build again.");
                }
            }
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(partial, destination);
        }

        private static string Get(string url)
        {
            Cancellation.ThrowIfRequested();
            using (var response = Create(url).GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                return reader.ReadToEnd();
        }

        private static string Post(string url, string body)
        {
            Cancellation.ThrowIfRequested();
            var request = Create(url);
            request.Method = "POST";
            request.ContentType = "application/x-www-form-urlencoded";
            var bytes = Encoding.ASCII.GetBytes(body);
            using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                return reader.ReadToEnd();
        }

        private static HttpWebRequest Create(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
            request.Timeout = 30000;
            request.ReadWriteTimeout = 30000;
            return request;
        }
    }
}
