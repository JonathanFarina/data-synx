// Copyright Wckd Rzr 2020 - All Rights Reserved
// Unauthorized copying of this file, via any medium is strictly prohibited
// Proprietary and confidential
//
// Created by Jonathan Farina on 06/07/2020
//
// AzureCloudStorage.cs
//
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DataSynx_Server.Models;
using Microsoft.Extensions.Configuration;

namespace DataSynx_Server.Data.CloudStorage
{
    public class AzureCloudStorage : ICloudStorage
    {

        private readonly string AzureCredentials;
        private readonly BlobContainerClient storageClient;
        private readonly string bucketName;

        public AzureCloudStorage(IConfiguration configuration)
        {
            AzureCredentials = configuration.GetValue<string>("AzureConnection");
            bucketName = configuration.GetValue<string>("AzureContainer");
            storageClient = new BlobContainerClient(AzureCredentials, bucketName);
        }

        public async Task DeleteFileAsync(string filename)
        {
            await storageClient.DeleteBlobAsync(filename);
        }

        public IEnumerable<CloudObject> ListObjects(string prefix)
        {
            foreach (BlobItem azureObject in storageClient.GetBlobs())
            {
                DateTimeOffset val = (DateTimeOffset)azureObject.Properties.LastModified;

                yield return new CloudObject
                {
                    key = azureObject.Properties.ETag.ToString(),
                    filename = azureObject.Name,
                    type = azureObject.Properties.ContentType,
                    size = (ulong)azureObject.Properties.ContentLength,
                    lastModified = val.DateTime
                };
            }
        }

        public async Task UploadFileAsync(Stream incomingFile, string filename)
        {

            BlobClient b = storageClient.GetBlobClient(filename);
              
            await b.UploadAsync(incomingFile, true);
            incomingFile.Close();
 
        }

        Task ICloudStorage.GetObjectAsync(string objectname)
        {
            throw new NotImplementedException();
        }
    }
}
