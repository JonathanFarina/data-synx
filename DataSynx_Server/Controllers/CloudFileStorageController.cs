using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using DataSynx_Server.Data.CloudStorage;
using System.Collections.Generic;

namespace DataSynx_Server.Controllers
{
    [Route("api/storage")]
    [ApiController]
    public class CloudFileStorageController : ControllerBase
    {

        private static ICloudStorage _storage;

        public CloudFileStorageController(ICloudStorage cloudStorage)
        {
            _storage = cloudStorage;
        }

        [HttpGet]
        public ActionResult<IEnumerable<String>> GetAllObjects()
            {
            var items = _storage.ListObjects("");

            if (items != null)
            {
                return Ok(items);
            }

            return NoContent();

        }

        [HttpPut("{filename}")]
        public async Task<ActionResult> UploadFile(string filename)
        {

            if (filename == null)
            {
                ModelState.AddModelError("File Name", "A file name must be included");
                return ValidationProblem(ModelState);
            }

            if (Request.ContentLength == 0)
            {
                ModelState.AddModelError("File Missing", "A file must be uploaded");
                return ValidationProblem(ModelState);
            }

            await _storage.UploadFileAsync(Request.Body, filename);
            return NoContent();
        }

        [HttpDelete("{filename}")]
        public async Task<ActionResult> DeleteFile(string filename)
        {
            if (filename == null)
            {
                ModelState.AddModelError("File Name", "A file name must be included");
                return ValidationProblem(ModelState);
            }

            try
            {
                await _storage.DeleteFileAsync(filename);
            }
            //HACK - We should be able to catch the Cloud API return code somehow rather than the generic Exception?
            catch (Exception)
            {
                return NotFound();
            }
           
            return Ok();
        }

        [HttpGet("{filename}")]
        public async Task<ActionResult> GetObject(string filename)
        {
            if (filename == null)
            {
                ModelState.AddModelError("File Name", "A file name must be included");
                return ValidationProblem(ModelState);
            }

            try
            {
                await _storage.GetObjectAsync(filename);
            }
            catch (Exception)
            {
                return NotFound();
            }

            return Ok();
        }
    }
}