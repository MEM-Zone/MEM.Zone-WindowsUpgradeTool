using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace WindowsUpgradeTool.Core
{
    /// <summary>One thing a remote run's device reports: what the window shows for a run here, as a line of JSON.</summary>
    [DataContract]
    public sealed class RemoteEvent
    {
        [DataMember(Name = "k", Order = 1)] public string Kind { get; set; }
        [DataMember(Name = "l", Order = 2, EmitDefaultValue = false)] public string Level { get; set; }
        [DataMember(Name = "t", Order = 3, EmitDefaultValue = false)] public string Text { get; set; }
        [DataMember(Name = "n", Order = 4, EmitDefaultValue = false)] public int? Number { get; set; }
        [DataMember(Name = "s", Order = 5, EmitDefaultValue = false)] public List<string> Steps { get; set; }
        [DataMember(Name = "c", Order = 6, EmitDefaultValue = false)] public List<ReadinessCheck> Checks { get; set; }
        /// <summary>When it happened on the device, UTC (round-trip format): replayed lines keep their own time.</summary>
        [DataMember(Name = "u", Order = 7, EmitDefaultValue = false)] public string Utc { get; set; }

        /// <summary>When it happened, in this computer's time; null for events without a time.</summary>
        public System.DateTime? Local =>
            System.DateTime.TryParse(Utc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
                ? t.ToLocalTime() : (System.DateTime?)null;
    }

    /// <summary>
    /// The device's side of a remote run writes these to its output instead of console text, so the launcher can show the
    /// same steps, circles and bars as a run on this device. Lines without the prefix are plain text (a crash, say).
    /// </summary>
    public static class RemoteEvents
    {
        /// <summary>Set in the environment of the tool the remote service starts.</summary>
        public const string Variable = "WINDOWSUPGRADETOOL_EVENTS";
        /// <summary>The record separator never appears in the tool's own text.</summary>
        public const string Prefix = "\u001EWUT";
        public const string Message = "m", Step = "s", Part = "p", Progress = "g", EndProgress = "e", Plan = "l", Checks = "c";

        private static readonly DataContractJsonSerializer Serializer = new DataContractJsonSerializer(typeof(RemoteEvent));

        public static string Line(RemoteEvent e)
        {
            using (var ms = new MemoryStream())
            {
                Serializer.WriteObject(ms, e);
                return Prefix + Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        /// <summary>The event a line carries; null for plain text or a line cut short.</summary>
        public static RemoteEvent Parse(string line)
        {
            if (line == null || !line.StartsWith(Prefix, System.StringComparison.Ordinal)) return null;
            try
            {
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(line.Substring(Prefix.Length))))
                    return (RemoteEvent)Serializer.ReadObject(ms);
            }
            catch (SerializationException)
            {
                return null;
            }
        }
    }
}
