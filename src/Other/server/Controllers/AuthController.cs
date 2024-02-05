using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc;

namespace server.Controllers
{
    [Route("api/auth")]
    [ApiController]
    public class AuthController : ControllerBase
    {
		public AuthController()
		{
		}

        [HttpGet]
        public ActionResult<String> authorise()
        {
            var items = "";

            if (items != null)
            {
                return Ok(items);
            }

            return NoContent();
        }
    }
}

