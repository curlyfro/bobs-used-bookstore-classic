using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;

namespace BobsBookstoreClassic.Data
{
    public interface IBookstoreConfiguration
    {
        void AddSetting(string key, string value);
        string GetSetting(string key);
        T GetSetting<T>(string key);
        void AddConnectionString(string key, string value);
        string GetConnectionString(string key);
    }

    public sealed class BookstoreConfiguration : IBookstoreConfiguration
    {
        private readonly Dictionary<string, string> _appSettings = new Dictionary<string, string>();
        private readonly Dictionary<string, string> _connectionStrings = new Dictionary<string, string>();

        public BookstoreConfiguration(IConfiguration configuration)
        {
            // Flatten the whole configuration tree into the slash-delimited key space used by
            // the SSM parameter loader in Program.cs, which strips the /BobsBookstore/ root and
            // calls AddSetting with keys such as "Authentication/Cognito/LocalClientId" and
            // "Files/BucketName". Mapping ':' to '/' makes JSON and SSM converge on one key
            // space, so callers need no knowledge of where a value came from.
            foreach (var kvp in configuration.AsEnumerable())
            {
                if (kvp.Value is null) continue;

                _appSettings[kvp.Key.Replace(':', '/')] = kvp.Value;
            }

            // Retain the legacy AppSettings section read for backward compatibility. Keys here
            // are stored unqualified, exactly as before.
            foreach (var child in configuration.GetSection("AppSettings").GetChildren())
            {
                if (child.Value is null) continue;

                _appSettings[child.Key] = child.Value;
            }

            // Environment variables take precedence over configuration files, matching the
            // prior behavior, and now applied uniformly across every flattened key.
            foreach (var key in _appSettings.Keys.ToList())
            {
                var fromEnvironment = Environment.GetEnvironmentVariable(key);
                if (fromEnvironment is not null)
                {
                    _appSettings[key] = fromEnvironment;
                }
            }

            // Load connection strings from IConfiguration
            var connectionStringsSection = configuration.GetSection("ConnectionStrings");
            foreach (var child in connectionStringsSection.GetChildren())
            {
                _connectionStrings[child.Key] = child.Value;
            }
        }

        public void AddSetting(string key, string value)
        {
            _appSettings[key] = value;
        }

        public string GetSetting(string key)
        {
            if (!_appSettings.TryGetValue(key, out var value))
            {
                throw new ConfigurationKeyNotFoundException(key, _appSettings.Keys);
            }

            return value;
        }

        public T GetSetting<T>(string key)
        {
            var value = GetSetting(key);
            return (T)Convert.ChangeType(value, typeof(T));
        }

        public void AddConnectionString(string key, string value)
        {
            _connectionStrings[key] = value;
        }

        public string GetConnectionString(string key)
        {
            if (!_connectionStrings.TryGetValue(key, out var value))
            {
                throw new ConfigurationKeyNotFoundException(key, _connectionStrings.Keys);
            }

            return value;
        }
    }
}
