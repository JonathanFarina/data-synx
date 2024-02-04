// Copyright Wckd Rzr 2020 - All Rights Reserved
// Unauthorized copying of this file, via any medium is strictly prohibited
// Proprietary and confidential
//
// Created by Jonathan Farina on 05/07/2020
//
// AmazonCloudStora

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DataSynx_Server.Models;
using Microsoft.Extensions.Configuration;

namespace DataSynx_Server.Data.CloudStorage
{
    public class AmazonCloudStorage :ICloudStorage
    {
        private readonly BasicAWSCredentials amazonCredential;
        private readonly AmazonS3Client storageClient;
        private readonly string bucketName;

        public AmazonCloudStorage(IAmazonS3 s3Client, IConfiguration configuration)
        {

            amazonCredential = new BasicAWSCredentials("AKIA3SWM5LQJBZWMBDQU", "lZGTzFcnRGav5qV0t/BtWbhRFp/yRkD5eaiVV6dw");
            storageClient = new AmazonS3Client(amazonCredential, RegionEndpoint.EUWest2);
            bucketName = configuration.GetValue<string>("AmazonCloudStorageBucket");

        }

        public Task DeleteFileAsync(string filename)
        {
            DeleteObjectRequest request = new DeleteObjectRequest
            {
                BucketName = bucketName,
                Key = filename
            };

            Task<DeleteObjectResponse> rawResponse = storageClient.DeleteObjectAsync(request);
            return rawResponse;
        }

        public IEnumerable<CloudObject> ListObjects(string prefix)
        {
            ListObjectsV2Request request = new ListObjectsV2Request
            {
                BucketName = bucketName,
            };

            Task<ListObjectsV2Response> rawResponses = storageClient.ListObjectsV2Async(request);

            foreach (S3Object cloudObject in rawResponses.Result.S3Objects)
            {
                yield return new CloudObject {
                    key = cloudObject.BucketName + '-' + cloudObject.Key,
                    filename = cloudObject.Key,
                    type = null,
                    size = (ulong)cloudObject.Size,
                    lastModified = cloudObject.LastModified
                };

            }
        }

        public async Task UploadFileAsync(Stream incomingFile, string filename)
        {

            using (var memoryStream = new MemoryStream())
            {
                await incomingFile.CopyToAsync(memoryStream);

                PutObjectResponse putResponse = await storageClient.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = bucketName,
                    InputStream = memoryStream,
                    Key = filename,
                });
            }
        }

        Task ICloudStorage.GetObjectAsync(string objectname)
        {
            throw new NotImplementedException();
        }
    }
}
