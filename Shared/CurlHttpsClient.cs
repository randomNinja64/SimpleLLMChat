using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Threading;

/// <summary>
/// Host-side curl.exe HTTPS fallback (CLI chat/embeddings, GUI models list).
/// Tool packages keep their own curl wrappers.
/// </summary>
public static class CurlHttpsClient
{
    /// <summary>
    /// Buffered JSON request: POSTs <paramref name="jsonBody"/> over a named pipe (the body
    /// never touches disk), or GETs (e.g. /models) when it is null. Returns the response
    /// body, or an error message when curl fails without output.
    /// </summary>
    public static string SendJson(string url, string apiKey, string jsonBody, out int exitCode)
    {
        try
        {
            string output = null;
            string error = null;
            Action<Process> consume = process =>
            {
                Thread errThread = StartStderrReader(process, text => error = text);
                output = process.StandardOutput.ReadToEnd();
                errThread.Join(5000);
            };

            exitCode = jsonBody == null
                ? Run("-X GET -H \"Accept: application/json\" \"" + url + "\"", apiKey, consume)
                : Post(url, apiKey, Encoding.UTF8.GetBytes(jsonBody), noBuffer: false, consume);

            if (exitCode != 0 && string.IsNullOrEmpty(output))
                return "cURL failed (exit " + exitCode + "): " + error;
            return output;
        }
        catch (Exception ex)
        {
            exitCode = -1;
            return "cURL fallback failed: " + ex.Message;
        }
    }

    /// <summary>
    /// POST JSON over a named pipe. <paramref name="consume"/> reads stdout while curl runs.
    /// Returns the process exit code.
    /// </summary>
    public static int Post(string url, string apiKey, byte[] body, bool noBuffer, Action<Process> consume)
    {
        if (body == null)
            body = new byte[0];

        string pipeName = "llmcurl_" + Guid.NewGuid().ToString("N");
        string args = (noBuffer ? "-N" : "")
            + " -X POST"
            + " -H \"Content-Type: application/json\""
            + " --data-binary \"@\\\\.\\pipe\\" + pipeName + "\""
            + " \"" + url + "\"";

        using (NamedPipeServerStream pipeServer = new NamedPipeServerStream(
            pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte))
        {
            return Run(args, apiKey, process =>
            {
                Thread pipeThread = new Thread(() =>
                {
                    try
                    {
                        pipeServer.WaitForConnection();
                        pipeServer.Write(body, 0, body.Length);
                        pipeServer.Flush();
                        pipeServer.Close();
                    }
                    catch { }
                });
                pipeThread.IsBackground = true;
                pipeThread.Start();

                if (consume != null)
                    consume(process);

                pipeThread.Join(5000);
            });
        }
    }

    private static int Run(string args, string apiKey, Action<Process> consume)
    {
        // Pass credentials via stdin, separately from the named pipe carrying JSON.
        bool authenticated = !string.IsNullOrEmpty(apiKey);
        if (authenticated && apiKey.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            throw new ArgumentException("Invalid authorization header.");
        ProcessStartInfo psi = new ProcessStartInfo
        {
            FileName = TlsCurlFallback.DefaultCurlPath,
            Arguments = "-q -s " + (authenticated ? "-H @- " : "") + args,
            RedirectStandardInput = authenticated,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using (Process process = Process.Start(psi))
        {
            if (authenticated)
            {
                byte[] header = Encoding.UTF8.GetBytes("Authorization: Bearer " + apiKey + "\n");
                using (var input = process.StandardInput.BaseStream) input.Write(header, 0, header.Length);
            }
            if (consume != null)
                consume(process);
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    private static Thread StartStderrReader(Process process, Action<string> onComplete)
    {
        Thread errThread = new Thread(() =>
        {
            string text = null;
            try { text = process.StandardError.ReadToEnd(); }
            catch { }
            if (onComplete != null)
                onComplete(text);
        });
        errThread.IsBackground = true;
        errThread.Start();
        return errThread;
    }
}
