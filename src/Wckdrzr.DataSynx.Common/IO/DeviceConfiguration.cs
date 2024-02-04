using System;
using System.Text.Json;
using Wckdrzr.DataSynx.Common.Extensions;
using Wckdrzr.DataSynx.Common.Models;

namespace Wckdrzr.DataSynx.Common.IO
{
	public static class DeviceConfiguration
	{
        static string configFilename = "datasynx.cfg";
        static string configPath = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData); //"~/Library/Application Support/Datasynx";

        public static DeviceConfig ReadConfig()
        {
            DeviceConfig config = null;
            string fullPath = configPath + "/" + configFilename;

            try
            {
                string jsonString = File.ReadAllText(fullPath);
                config = JsonSerializer.Deserialize<DeviceConfig>(jsonString);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Data Synx - Unable to read config file: {ex.Message}");
                return null;
            }

            return config;
        }

        public static bool WriteConfig(DeviceConfig config)
        {
            try
            {
                string jsonString = JsonSerializer.Serialize(config);
                File.WriteAllText(configPath + "/" + configFilename, jsonString);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Data Synx - Unable to write config file: {ex.Message}");
                return false;
            }

            return true;
        }

        public static DeviceConfig CreateDeviceConfig(string seed)
        {
            DeviceConfig dc = new DeviceConfig();
            long id = Time.Epoc();
            string deviceID = string.Concat(id.ToString(), seed);
            dc.DeviceGUID = seed.SHA256Hash();
            dc.username = seed;

            WriteConfig(dc);

            return dc;
        }
    }
}

