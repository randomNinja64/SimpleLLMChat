using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// Minimal client for OpenAI-compatible <c>/models</c>. Uses <see cref="TlsConfig"/>
    /// and an optional curl.exe HTTPS fallback (shared with the CLI).
    /// </summary>
    public static class ModelsClient
    {
        private sealed class ModelsException : Exception
        {
            public ModelsException(string message) : base(message) { }
            public ModelsException(string message, Exception inner) : base(message, inner) { }
        }

        /// <summary>
        /// Fetches model ids from <c>{baseUrl}/models</c>.
        /// Throws if the server is unreachable or the response is invalid.
        /// </summary>
        public static IList<string> ListModels(string baseUrl, string apiKey)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new ModelsException("LLM server URL is empty.");

            TlsConfig.EnsureModernProtocols();

            string error;
            string body = JsonHttpClient.Get(baseUrl.Trim().TrimEnd('/') + "/models", apiKey, 30000, out error);
            if (body == null)
                throw new ModelsException("Unable to reach /models: " + error);
            return ParseModelIds(body);
        }

        private static IList<string> ParseModelIds(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                throw new ModelsException("Models response was empty.");

            JObject root;
            try
            {
                root = JObject.Parse(body);
            }
            catch (Exception ex)
            {
                throw new ModelsException("Models response was not valid JSON.", ex);
            }

            JArray data = root["data"] as JArray;
            if (data == null)
                throw new ModelsException("Models response missing 'data' array.");

            List<string> ids = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JToken item in data)
            {
                JObject obj = item as JObject;
                if (obj == null)
                    continue;
                JToken idToken = obj["id"];
                if (idToken == null || idToken.Type != JTokenType.String)
                    continue;
                string id = ((string)idToken).Trim();
                if (id.Length == 0 || !seen.Add(id))
                    continue;
                ids.Add(id);
            }

            if (ids.Count == 0)
                throw new ModelsException("Models response contained no model ids.");

            ids.Sort(StringComparer.OrdinalIgnoreCase);
            return ids;
        }
    }
}
