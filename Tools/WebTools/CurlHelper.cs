using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

namespace WebTools
{
    internal static class CurlHelper
    {
        // Windows doubles backslashes before embedded quotes and the closing quote.
        private static string QuoteArg(string value)
        {
            StringBuilder quoted = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in value ?? string.Empty)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes);
                quoted.Append(c);
                backslashes = 0;
            }
            quoted.Append('\\', backslashes * 2).Append('"');
            return quoted.ToString();
        }

        // Keep each argument separate until the Windows command line is built.
        private static string BuildArguments(string url, string[] options, string[] headers = null,
            bool includeUserAgent = true)
        {
            var args = new List<string>();
            if (options != null) args.AddRange(options); // curl requires -q to come first.
            args.Add("-s");
            args.Add("-L");
            if (includeUserAgent)
            {
                args.Add("-H");
                args.Add("User-Agent: " + ToolHelper.GetConfigValue("useragent"));
            }
            if (headers != null)
                foreach (string header in headers)
                {
                    args.Add("-H");
                    args.Add(header);
                }
            args.Add("--url");
            args.Add(url);
            return string.Join(" ", args.ConvertAll(QuoteArg));
        }

        public static string Execute(string url, out int exitCode,
            string[] extraFlags = null, bool combineErrorOutput = true, params string[] extraHeaders)
        {
            string arguments = BuildArguments(url, extraFlags, extraHeaders);
            return ToolHelper.ExecuteProcess("curl.exe", arguments, out exitCode, combineErrorOutput);
        }

        /// <summary>
        /// POSTs a JSON body via curl. The body is written to a named pipe so it
        /// is not quoted on the command line. Optional extra headers (e.g. Authorization).
        /// </summary>
        public static string PostJson(string url, string jsonBody, out int exitCode,
            bool combineErrorOutput = true, params string[] extraHeaders)
        {
            byte[] body = Encoding.UTF8.GetBytes(jsonBody ?? "");
            string pipeName = "webcurl_" + Guid.NewGuid().ToString("N");
            string arguments = BuildArguments(url, new[] {
                "-X", "POST", "-H", "Content-Type: application/json", "--data-binary", @"@\\.\pipe\" + pipeName
            }, extraHeaders, includeUserAgent: false);

            using (NamedPipeServerStream pipe = new NamedPipeServerStream(
                pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte))
            {
                Thread writer = new Thread(delegate()
                {
                    try
                    {
                        pipe.WaitForConnection();
                        if (body.Length > 0)
                            pipe.Write(body, 0, body.Length);
                        pipe.Flush();
                        pipe.Close();
                    }
                    catch
                    {
                    }
                });
                writer.IsBackground = true;
                writer.Start();

                string output = ToolHelper.ExecuteProcess(
                    "curl.exe", arguments, out exitCode, combineErrorOutput);
                writer.Join(5000);
                return output;
            }
        }

        public static byte[] GetImageBytes(string url)
        {
            var start = new ProcessStartInfo("curl.exe")
            {
                Arguments = BuildArguments(url, new[] {
                    "-q", "-f", "--globoff", "--max-filesize", "10M"
                }),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using (Process curl = Process.Start(start))
            using (var data = new MemoryStream())
            {
                curl.StandardOutput.BaseStream.CopyTo(data);
                curl.WaitForExit();

                if (curl.ExitCode == 63)
                    throw new IOException("Image downloads are not to exceed 10 MiB.");
                if (curl.ExitCode != 0)
                    throw new IOException("Image download failed (curl exit code " + curl.ExitCode + ").");
                return data.ToArray();
            }
        }

        public static string[] FirecrawlAuthHeaders(string apiKey)
        {
            return string.IsNullOrWhiteSpace(apiKey)
                ? new string[0]
                : new[] { "Authorization: Bearer " + apiKey.Trim() };
        }
    }
}
