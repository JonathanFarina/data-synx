using System;
using System.IO;
using DataSynx.Models;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Collections;
using System.Text;
using System.Threading.Tasks;

namespace DataSynx.Operations
{
	public class UserConfiguration
	{
		string configFilename = "datasynx.cfg";
		string configPath = "~/Library/Application Support/Datasynx";

        public UserConfig ClientConfig
        {
            get
            {
                return ReadConfig();
            }
            set
            {
                WriteConfig(value);
            }
        }

        public ServerConfig ServerConfig
        {
            get
            {
                Task<ServerConfig> task = Task.Run<ServerConfig>(async () => await ReadServerConfigAsync());
                return task.Result;
            }
            set
            {
                WriteServerConfig(value);
            }
        }

        private async void WriteServerConfig(ServerConfig value)
        {
            using (var httpClient = new HttpClient())
            {
                var requestString = JsonSerializer.Serialize(ServerConfig);

                // Setup the HttpClient and make the call and get the relevant data.
                httpClient.BaseAddress = new Uri("https://datasynx.com");

                httpClient.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

                var request = new HttpRequestMessage(HttpMethod.Post, $"/api/userInfo");
                request.Content = new StringContent(requestString, System.Text.Encoding.UTF8, "application/json");

                HttpResponseMessage response = await httpClient.SendAsync(request);
                var responseContent = response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                {
                    Console.WriteLine("Successful");
                    Console.WriteLine(responseContent);
                }
                else
                {
                    Console.WriteLine("Not successful");
                }
            }
        }

        private async Task<ServerConfig> ReadServerConfigAsync()
        {
            using (var httpClient = new HttpClient())
            {
               
                var byteArray = Encoding.ASCII.GetBytes($"{ClientConfig.username}:{ClientConfig.password}");

                // Setup the HttpClient and make the call and get the relevant data.
                httpClient.BaseAddress = new Uri("https://datasynx.com");

                httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(byteArray));
                httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                var request = new HttpRequestMessage(HttpMethod.Get, $"/api/userInfo");
                request.Content = new StringContent(ClientConfig.id, System.Text.Encoding.UTF8, "application/json");

                HttpResponseMessage response = await httpClient.SendAsync(request);
                var responseContent = response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                {
                    Console.WriteLine("Successful");
                    return JsonSerializer.Deserialize<ServerConfig>(responseContent.Result);
                }
                else
                {
                    Console.WriteLine("Not successful");
                }
                return null;
            }
        }

        public UserConfiguration()
		{
            if (!Directory.Exists(configPath))
			{
                try
                {
                    DirectoryInfo di = Directory.CreateDirectory(configPath);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Data Synx - Unable to create application directory: {ex.Message}");
                }
            }
        }

		private bool WriteConfig(UserConfig config)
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

        private UserConfig ReadConfig()
        {
            UserConfig config=null;
            string fullPath = configPath + "/" + configFilename;

            try
            {
                string jsonString = File.ReadAllText(fullPath);
                config = JsonSerializer.Deserialize<UserConfig>(jsonString);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Data Synx - Unable to read config file: {ex.Message}");
                return null;
            }

            return config;

        }
    }
}

