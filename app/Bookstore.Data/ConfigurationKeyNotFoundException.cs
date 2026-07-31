using System;
using System.Collections.Generic;
using System.Linq;

namespace BobsBookstoreClassic.Data
{
    /// <summary>
    /// Thrown when a configuration setting or connection string is requested but not present.
    /// </summary>
    /// <remarks>
    /// The message names the missing key and, when they exist, the sibling keys that share its
    /// prefix, so an operator can spot a typo or a section that was never populated.
    /// It deliberately carries key NAMES only. Configuration values here include connection
    /// strings and Cognito client identifiers, so no value is ever interpolated into the message
    /// or stored on this exception, which keeps it safe to log.
    /// </remarks>
    public sealed class ConfigurationKeyNotFoundException : Exception
    {
        public ConfigurationKeyNotFoundException(string key, IEnumerable<string> availableKeys)
            : base(BuildMessage(key, availableKeys))
        {
            Key = key;
        }

        /// <summary>The configuration key that could not be resolved.</summary>
        public string Key { get; }

        private static string BuildMessage(string key, IEnumerable<string> availableKeys)
        {
            var keys = (availableKeys ?? Enumerable.Empty<string>())
                .Where(k => !string.IsNullOrEmpty(k))
                .ToList();

            var message = $"Configuration key '{key}' was not found.";

            if (keys.Count == 0)
            {
                return message + " No configuration keys are present.";
            }

            var siblings = GetSiblings(key, keys);

            return siblings.Count == 0
                ? message
                : message + $" Keys sharing the prefix '{GetPrefix(key)}': {string.Join(", ", siblings)}.";
        }

        private static List<string> GetSiblings(string key, IEnumerable<string> keys)
        {
            var prefix = GetPrefix(key);

            if (prefix.Length == 0)
            {
                return new List<string>();
            }

            return keys
                .Where(k => !string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string GetPrefix(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return string.Empty;
            }

            var lastSeparator = key.LastIndexOfAny(new[] { '/', ':' });

            return lastSeparator <= 0 ? string.Empty : key.Substring(0, lastSeparator + 1);
        }
    }
}
