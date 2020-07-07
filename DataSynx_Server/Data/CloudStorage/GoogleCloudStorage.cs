using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;
using Microsoft.Extensions.Configuration;

using DataSynx_Server.Models;

namespace DataSynx_Server.Data.CloudStorage
{
    public class GoogleCloudStorage : ICloudStorage
    {
        private readonly GoogleCredential googleCredential;
        private readonly StorageClient storageClient;
        private readonly string bucketName;

        public GoogleCloudStorage(IConfiguration configuration)
        {
            googleCredential = GoogleCredential.FromFile(configuration.GetValue<string>("GoogleCredentialFile"));
            storageClient = StorageClient.Create(googleCredential);
            bucketName = configuration.GetValue<string>("GoogleCloudStorageBucket");
        }

        public async Task UploadFileAsync(Stream incomingFile, string filename)
        {
            using (var memoryStream = new MemoryStream())
            {
                await incomingFile.CopyToAsync(memoryStream);
                var dataObject = await storageClient.UploadObjectAsync(bucketName, filename, null, memoryStream);
            }
        }

        public async Task DeleteFileAsync(string filename)
        {
            await storageClient.DeleteObjectAsync(bucketName, filename);
        }

        public IEnumerable<CloudObject> ListObjects(string prefix)
        {
            var listObjectsOptions = new ListObjectsOptions
            {
                Fields = "items,nextPageToken"
            };

            var rawResponses = storageClient.ListObjects(bucketName,null,listObjectsOptions);
              
            foreach (var googleObject in rawResponses)
            {
                yield return new CloudObject {
                    key = googleObject.Id,
                    filename = googleObject.Name,
                    type = googleObject.ContentType,
                    size = googleObject.Size,
                    lastModified = googleObject.TimeCreated
                };
            }

        }
    
    }
}