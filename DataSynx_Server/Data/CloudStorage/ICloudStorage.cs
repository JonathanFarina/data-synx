using System;
using Microsoft.AspNetCore.Http;
using System.Threading.Tasks;
using System.IO;
using System.Collections.Generic;
using DataSynx_Server.Models;

namespace DataSynx_Server.Data.CloudStorage
{
    public interface ICloudStorage
    {
        Task UploadFileAsync(Stream incomingFile, string filename);
        Task DeleteFileAsync(string filename);
        Task GetObjectAsync(string objectname);
        IEnumerable<CloudObject> ListObjects(string prefix);
    }
}
