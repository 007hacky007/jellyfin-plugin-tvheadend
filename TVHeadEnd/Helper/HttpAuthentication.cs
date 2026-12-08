using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace TVHeadEnd.Helper
{
    /// <summary>
    /// Builds an Authorization header for a Basic or Digest challenge.
    /// </summary>
    /// <remarks>
    /// .NET's own Digest support rejects TVHeadend's challenge because TVHeadend sends
    /// <c>qop=auth</c> without quotes, so the plugin answers the challenge itself with a parser
    /// that accepts quoted and unquoted values (RFC 7616, qop "auth" or none, MD5 or SHA-256,
    /// with or without -sess).
    /// </remarks>
    public static class HttpAuthentication
    {
        /// <summary>
        /// Picks the strongest supported challenge and returns the header that answers it.
        /// </summary>
        /// <param name="challenges">The WWW-Authenticate headers of a 401 response.</param>
        /// <param name="credential">The credentials.</param>
        /// <param name="method">The request method.</param>
        /// <param name="uri">The request URI.</param>
        /// <returns>The header, or <c>null</c> when no challenge is supported.</returns>
        public static AuthenticationHeaderValue? Answer(HttpHeaderValueCollection<AuthenticationHeaderValue> challenges, NetworkCredential credential, string method, Uri uri)
        {
            ArgumentNullException.ThrowIfNull(challenges);
            ArgumentNullException.ThrowIfNull(credential);
            ArgumentNullException.ThrowIfNull(uri);

            AuthenticationHeaderValue? basic = null;
            foreach (var challenge in challenges)
            {
                if (string.Equals(challenge.Scheme, "Digest", StringComparison.OrdinalIgnoreCase))
                {
                    string? digest = Digest(Parse(challenge.Parameter ?? string.Empty), credential, method, uri.PathAndQuery);
                    if (digest != null)
                    {
                        return new AuthenticationHeaderValue("Digest", digest);
                    }
                }
                else if (string.Equals(challenge.Scheme, "Basic", StringComparison.OrdinalIgnoreCase))
                {
                    basic = new AuthenticationHeaderValue(
                        "Basic",
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(credential.UserName + ":" + credential.Password)));
                }
            }

            return basic;
        }

        /// <summary>
        /// Parses the parameters of a challenge: comma-separated key=value pairs whose values may
        /// be quoted strings (with backslash escapes) or bare tokens.
        /// </summary>
        /// <param name="parameter">The challenge parameters, after the scheme.</param>
        /// <returns>The parameters, keys in lower case.</returns>
        public static Dictionary<string, string> Parse(string parameter)
        {
            ArgumentNullException.ThrowIfNull(parameter);

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int i = 0;
            while (i < parameter.Length)
            {
                while (i < parameter.Length && (parameter[i] == ',' || char.IsWhiteSpace(parameter[i])))
                {
                    i++;
                }

                int keyStart = i;
                while (i < parameter.Length && parameter[i] != '=' && parameter[i] != ',')
                {
                    i++;
                }

                string key = parameter[keyStart..i].Trim();
                if (i >= parameter.Length || parameter[i] != '=')
                {
                    continue;
                }

                i++;
                while (i < parameter.Length && char.IsWhiteSpace(parameter[i]))
                {
                    i++;
                }

                var value = new StringBuilder();
                if (i < parameter.Length && parameter[i] == '"')
                {
                    i++;
                    while (i < parameter.Length && parameter[i] != '"')
                    {
                        if (parameter[i] == '\\' && i + 1 < parameter.Length)
                        {
                            i++;
                        }

                        value.Append(parameter[i]);
                        i++;
                    }

                    i++;
                }
                else
                {
                    while (i < parameter.Length && parameter[i] != ',')
                    {
                        value.Append(parameter[i]);
                        i++;
                    }
                }

                if (key.Length > 0)
                {
                    result[key] = value.ToString().Trim();
                }
            }

            return result;
        }

        private static string? Digest(Dictionary<string, string> challenge, NetworkCredential credential, string method, string path)
        {
            if (!challenge.TryGetValue("realm", out string? realm) || !challenge.TryGetValue("nonce", out string? nonce))
            {
                return null;
            }

            string algorithm = challenge.GetValueOrDefault("algorithm", "MD5");
            bool sha256 = algorithm.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase);
            if (!sha256 && !algorithm.StartsWith("MD5", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            bool session = algorithm.EndsWith("-sess", StringComparison.OrdinalIgnoreCase);
            string? qop = null;
            if (challenge.TryGetValue("qop", out string? offered))
            {
                foreach (string option in offered.Split(','))
                {
                    if (string.Equals(option.Trim(), "auth", StringComparison.OrdinalIgnoreCase))
                    {
                        qop = "auth";
                    }
                }

                if (qop == null)
                {
                    // Only auth-int offered: that needs the body hash, which a GET does not have to send.
                    return null;
                }
            }

            string cnonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            const string NonceCount = "00000001";

            string ha1 = Hash(credential.UserName + ":" + realm + ":" + credential.Password, sha256);
            if (session)
            {
                ha1 = Hash(ha1 + ":" + nonce + ":" + cnonce, sha256);
            }

            string ha2 = Hash(method + ":" + path, sha256);
            string response = qop == null
                ? Hash(ha1 + ":" + nonce + ":" + ha2, sha256)
                : Hash(ha1 + ":" + nonce + ":" + NonceCount + ":" + cnonce + ":" + qop + ":" + ha2, sha256);

            var header = new StringBuilder();
            header.Append(CultureInfo.InvariantCulture, $"username=\"{Escape(credential.UserName)}\", realm=\"{Escape(realm)}\", nonce=\"{Escape(nonce)}\", uri=\"{Escape(path)}\"");
            if (challenge.ContainsKey("algorithm"))
            {
                header.Append(CultureInfo.InvariantCulture, $", algorithm={algorithm}");
            }

            if (qop != null)
            {
                header.Append(CultureInfo.InvariantCulture, $", qop={qop}, nc={NonceCount}, cnonce=\"{cnonce}\"");
            }

            header.Append(CultureInfo.InvariantCulture, $", response=\"{response}\"");
            if (challenge.TryGetValue("opaque", out string? opaque))
            {
                header.Append(CultureInfo.InvariantCulture, $", opaque=\"{Escape(opaque)}\"");
            }

            return header.ToString();
        }

        private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

#pragma warning disable CA5351 // MD5 is what HTTP Digest authentication uses.
        private static string Hash(string value, bool sha256)
        {
            byte[] data = Encoding.UTF8.GetBytes(value);
            return Convert.ToHexString(sha256 ? SHA256.HashData(data) : MD5.HashData(data)).ToLowerInvariant();
        }
#pragma warning restore CA5351
    }
}
