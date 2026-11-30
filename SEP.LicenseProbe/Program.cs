using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace SEP.LicenseProbe
{
    internal static class Program
    {
        private const string DllName = "lsapiw32.dll";

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        private static extern int VLSinitialize();

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        private static extern int VLScleanup();

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        private static extern int VLSerrorHandle(int state);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        private static extern int VLSsetServerPort(int port);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        private static extern int VLSsetTimeoutInterval(int sec);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private static extern int VLSsetContactServer(string host);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private static extern int VLSgetServInfo(string host, byte[] servInfo, IntPtr unused1, IntPtr unused2);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
        private static extern int VLSgetFeatureInfo(IntPtr name, IntPtr version, int index, IntPtr unused1, byte[] featInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private static extern int VLSgetClientInfo(string name, string version, int index, IntPtr unused1, byte[] clientInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private static extern int LSGetMessage(int handle, int errCode, byte[] msgBuf, int bufLen);

        private static readonly Regex VendorTokenRegex = new Regex(@"[A-Za-z0-9_\-\.\s:/\(\)]{6,}", RegexOptions.Compiled);

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            string server = "";
            int port = 4545;
            int timeoutSeconds = 5;
            bool includeClients = true;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if ((a == "--server" || a == "-s") && i + 1 < args.Length)
                    server = args[++i].Trim();
                else if ((a == "--port" || a == "-p") && i + 1 < args.Length && int.TryParse(args[++i], out int p))
                    port = p;
                else if ((a == "--timeout" || a == "-t") && i + 1 < args.Length && int.TryParse(args[++i], out int t))
                    timeoutSeconds = Math.Max(1, Math.Min(30, t));
                else if (a == "--no-clients")
                    includeClients = false;
                else if (a == "--clients")
                    includeClients = true;
            }

            if (string.IsNullOrWhiteSpace(server))
            {
                ParseDefaultFromEnv(out server, out port);
            }

            var rulesSw = Stopwatch.StartNew();
            bool rulesPortOpen = ProbeTcpPort(server, port + 1, Math.Min(1500, timeoutSeconds * 1000));
            rulesSw.Stop();
            int rulesLatencyMs = (int)rulesSw.ElapsedMilliseconds;

            try
            {
                VLSinitialize();
                VLSerrorHandle(0);
                VLSsetTimeoutInterval(timeoutSeconds);
                VLSsetServerPort(port);
                VLSsetContactServer(server);

                try
                {
                    var rmsSw = Stopwatch.StartNew();
                    byte[] sbuf = new byte[4096];
                    BitConverter.GetBytes(368).CopyTo(sbuf, 0);
                    int rcs = VLSgetServInfo(server, sbuf, IntPtr.Zero, IntPtr.Zero);
                    rmsSw.Stop();
                    int rmsLatencyMs = (int)rmsSw.ElapsedMilliseconds;
                    if (rcs != 0)
                    {
                        string errMsg = GetRmsErrorMessage(rcs);
                        WriteErrorJson(server, port, rulesPortOpen, rulesLatencyMs, rmsLatencyMs, rcs, errMsg);
                        return 1;
                    }

                    string rmsVersion = $"{BitConverter.ToInt32(sbuf, 4)}.{BitConverter.ToInt32(sbuf, 8)}";
                    var features = new List<FeatureRecord>();

                    byte[] buf = new byte[4096];
                    byte[] cbuf = new byte[4096];

                    for (int idx = 0; idx < 1000; idx++)
                    {
                        Array.Clear(buf, 0, buf.Length);
                        BitConverter.GetBytes(1772).CopyTo(buf, 0);
                        int rc = VLSgetFeatureInfo(IntPtr.Zero, IntPtr.Zero, idx, IntPtr.Zero, buf);
                        if (rc != 0) break;

                        string fname = ReadCStr(buf, 4, 64);
                        string ver = ReadCStr(buf, 68, 64);
                        int licType = BitConverter.ToInt32(buf, 132);
                        int trialDays = BitConverter.ToInt32(buf, 136);
                        int birth = BitConverter.ToInt32(buf, 140);
                        int death = BitConverter.ToInt32(buf, 144);
                        int total = BitConverter.ToInt32(buf, 148);
                        int resv = BitConverter.ToInt32(buf, 152);
                        int inUseResv = BitConverter.ToInt32(buf, 156);
                        int inUseFree = BitConverter.ToInt32(buf, 164);
                        int inUse = inUseResv + inUseFree;

                        string vendorInfo = ExtractVendorInfo(buf);
                        string parentFeature = ExtractParentFeature(vendorInfo);

                        var feat = new FeatureRecord
                        {
                            Index = idx,
                            Feature = fname,
                            Version = ver,
                            LicenseType = licType == 1 ? "Trial" : "Normal",
                            TrialDays = trialDays,
                            Total = total,
                            InUse = inUse,
                            Reserved = resv,
                            StartDate = FormatEpoch(birth, false),
                            Expires = FormatEpoch(death, false) ?? "Permanent",
                            IsPermanent = death <= 0 || death == int.MaxValue,
                            VendorInfo = vendorInfo,
                            ParentFeature = parentFeature
                        };

                        if (includeClients && inUse > 0)
                        {
                            for (int cidx = 0; cidx < 500; cidx++)
                            {
                                Array.Clear(cbuf, 0, cbuf.Length);
                                int crc = VLSgetClientInfo(fname, ver, cidx, IntPtr.Zero, cbuf);
                                if (crc != 0) break;

                                feat.Clients.Add(new ClientRecord
                                {
                                    User = ReadCStr(cbuf, 0, 64),
                                    Group = ReadCStr(cbuf, 68, 64),
                                    StartTime = FormatEpoch(BitConverter.ToInt32(cbuf, 132), true) ?? "",
                                    Host = ReadCStr(cbuf, 148, 64),
                                    Display = ReadCStr(cbuf, 212, 64)
                                });
                            }
                        }

                        features.Add(feat);
                    }

                    WriteSuccessJson(server, port, rmsVersion, rulesPortOpen, rulesLatencyMs, rmsLatencyMs, features);
                    return 0;
                }
                finally
                {
                    VLScleanup();
                }
            }
            catch (Exception ex)
            {
                WriteErrorJson(server, port, rulesPortOpen, rulesLatencyMs, 0, -1, ex.Message);
                return 2;
            }
        }

        private static void ParseDefaultFromEnv(out string server, out int port)
        {
            server = "192.168.2.250";
            port = 4545;
            string? list = Environment.GetEnvironmentVariable("AVEVA_LICENSE_SERVER_LIST");
            if (string.IsNullOrWhiteSpace(list)) return;
            string first = list.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            int at = first.IndexOf('@');
            if (at > 0 && at < first.Length - 1)
            {
                if (int.TryParse(first.Substring(0, at).Trim(), out int p)) port = p;
                server = first.Substring(at + 1).Trim();
            }
            else if (!string.IsNullOrWhiteSpace(first))
            {
                server = first;
            }
        }

        private static bool ProbeTcpPort(string host, int port, int timeoutMs)
        {
            try
            {
                using var tcp = new TcpClient();
                var ar = tcp.BeginConnect(host, port, null, null);
                bool ok = ar.AsyncWaitHandle.WaitOne(timeoutMs, false);
                if (ok && tcp.Connected)
                {
                    tcp.EndConnect(ar);
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static string GetRmsErrorMessage(int rc)
        {
            try
            {
                byte[] mbuf = new byte[512];
                LSGetMessage(0, rc, mbuf, mbuf.Length);
                string msg = ReadCStr(mbuf, 0, mbuf.Length).Trim();
                return string.IsNullOrWhiteSpace(msg) ? $"Sentinel RMS error {rc}" : msg;
            }
            catch
            {
                return $"Sentinel RMS error {rc}";
            }
        }

        private static string ReadCStr(byte[] data, int offset, int maxLen)
        {
            int end = offset;
            int limit = Math.Min(data.Length, offset + maxLen);
            while (end < limit && data[end] != 0) end++;
            return Encoding.ASCII.GetString(data, offset, end - offset);
        }

        private static string? FormatEpoch(int ts, bool withTime)
        {
            if (ts <= 0 || ts == int.MaxValue) return null;
            try
            {
                var dt = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
                return dt.ToString(withTime ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            catch
            {
                return ts.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static string ExtractVendorInfo(byte[] buf)
        {
            string tail = Encoding.ASCII.GetString(buf, 240, Math.Min(1500, buf.Length - 240));
            var list = new List<string>(2);
            foreach (Match m in VendorTokenRegex.Matches(tail))
            {
                string v = m.Value.Trim();
                if (v.Length == 0) continue;
                list.Add(v);
                if (list.Count == 2) break;
            }
            return string.Join(" | ", list);
        }

        private static string ExtractParentFeature(string vendorInfo)
        {
            if (string.IsNullOrWhiteSpace(vendorInfo)) return "";
            int idx = vendorInfo.IndexOf("___", StringComparison.Ordinal);
            if (idx <= 0) return "";
            string parent = vendorInfo.Substring(0, idx).Trim();
            return string.Equals(parent, "NONE", StringComparison.OrdinalIgnoreCase) ? "" : parent;
        }

        private static void WriteErrorJson(string server, int port, bool rulesPortOpen, int rulesLatencyMs, int rmsLatencyMs, int errorCode, string errorMessage)
        {
            var sb = new StringBuilder(512);
            sb.Append('{');
            sb.Append("\"ok\":false,");
            sb.Append("\"server\":").Append(JsonStr(server)).Append(',');
            sb.Append("\"port\":").Append(port).Append(',');
            sb.Append("\"rms_latency_ms\":").Append(rmsLatencyMs).Append(',');
            sb.Append("\"rules_port\":").Append(port + 1).Append(',');
            sb.Append("\"rules_port_open\":").Append(rulesPortOpen ? "true" : "false").Append(',');
            sb.Append("\"rules_latency_ms\":").Append(rulesLatencyMs).Append(',');
            sb.Append("\"error_code\":").Append(errorCode).Append(',');
            sb.Append("\"error\":").Append(JsonStr(errorMessage)).Append(',');
            sb.Append("\"queried_at\":").Append(JsonStr(DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture))).Append(',');
            sb.Append("\"features\":[]");
            sb.Append('}');
            Console.WriteLine(sb.ToString());
        }

        private static void WriteSuccessJson(string server, int port, string rmsVersion, bool rulesPortOpen, int rulesLatencyMs, int rmsLatencyMs, List<FeatureRecord> features)
        {
            var sb = new StringBuilder(8192);
            sb.Append('{');
            sb.Append("\"ok\":true,");
            sb.Append("\"server\":").Append(JsonStr(server)).Append(',');
            sb.Append("\"port\":").Append(port).Append(',');
            sb.Append("\"rms_latency_ms\":").Append(rmsLatencyMs).Append(',');
            sb.Append("\"rules_port\":").Append(port + 1).Append(',');
            sb.Append("\"rules_port_open\":").Append(rulesPortOpen ? "true" : "false").Append(',');
            sb.Append("\"rules_latency_ms\":").Append(rulesLatencyMs).Append(',');
            sb.Append("\"rms_version\":").Append(JsonStr(rmsVersion)).Append(',');
            sb.Append("\"queried_at\":").Append(JsonStr(DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture))).Append(',');
            sb.Append("\"total_features\":").Append(features.Count).Append(',');
            sb.Append("\"features\":[");
            for (int i = 0; i < features.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var f = features[i];
                sb.Append('{');
                sb.Append("\"index\":").Append(f.Index).Append(',');
                sb.Append("\"feature\":").Append(JsonStr(f.Feature)).Append(',');
                sb.Append("\"version\":").Append(JsonStr(f.Version)).Append(',');
                sb.Append("\"license_type\":").Append(JsonStr(f.LicenseType)).Append(',');
                sb.Append("\"trial_days\":").Append(f.TrialDays).Append(',');
                sb.Append("\"total\":").Append(f.Total).Append(',');
                sb.Append("\"in_use\":").Append(f.InUse).Append(',');
                sb.Append("\"reserved\":").Append(f.Reserved).Append(',');
                sb.Append("\"start_date\":").Append(JsonStr(f.StartDate ?? "")).Append(',');
                sb.Append("\"expires\":").Append(JsonStr(f.Expires)).Append(',');
                sb.Append("\"is_permanent\":").Append(f.IsPermanent ? "true" : "false").Append(',');
                sb.Append("\"parent_feature\":").Append(JsonStr(f.ParentFeature)).Append(',');
                sb.Append("\"vendor_info\":").Append(JsonStr(f.VendorInfo)).Append(',');
                sb.Append("\"clients\":[");
                for (int j = 0; j < f.Clients.Count; j++)
                {
                    if (j > 0) sb.Append(',');
                    var c = f.Clients[j];
                    sb.Append('{');
                    sb.Append("\"user\":").Append(JsonStr(c.User)).Append(',');
                    sb.Append("\"host\":").Append(JsonStr(c.Host)).Append(',');
                    sb.Append("\"group\":").Append(JsonStr(c.Group)).Append(',');
                    sb.Append("\"display\":").Append(JsonStr(c.Display)).Append(',');
                    sb.Append("\"start_time\":").Append(JsonStr(c.StartTime));
                    sb.Append('}');
                }
                sb.Append("]}");
            }
            sb.Append("]}");
            Console.WriteLine(sb.ToString());
        }

        private static string JsonStr(string? s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (char ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20)
                            sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(ch);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private sealed class FeatureRecord
        {
            public int Index;
            public string Feature = "";
            public string Version = "";
            public string LicenseType = "Normal";
            public int TrialDays;
            public int Total;
            public int InUse;
            public int Reserved;
            public string? StartDate;
            public string Expires = "Permanent";
            public bool IsPermanent;
            public string ParentFeature = "";
            public string VendorInfo = "";
            public List<ClientRecord> Clients = new List<ClientRecord>();
        }

        private sealed class ClientRecord
        {
            public string User = "";
            public string Host = "";
            public string Group = "";
            public string Display = "";
            public string StartTime = "";
        }
    }
}
