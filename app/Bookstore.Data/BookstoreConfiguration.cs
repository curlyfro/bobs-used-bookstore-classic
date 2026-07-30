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
            // Load app settings from IConfiguration (equivalent to AppSettings section)
            var appSettingsSection = configuration.GetSection("AppSettings");
            foreach (var child in appSettingsSection.GetChildren())
            {
                _appSettings[child.Key] = child.Value;
                if (Environment.GetEnvironmentVariable(child.Key) != null)
                {
                    _appSettings[child.Key] = Environment.GetEnvironmentVariable(child.Key);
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
            return _appSettings[key];
        }

        public T GetSetting<T>(string key)
        {
            var value = _appSettings[key];
            return (T)Convert.ChangeType(value, typeof(T));
        }

        public void AddConnectionString(string key, string value)
        {
            _connectionStrings[key] = value;
        }

        public string GetConnectionString(string key)
        {
            return _connectionStrings[key];
        }
    }
}
