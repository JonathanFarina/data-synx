using System;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Generic;

namespace server.Controllers
{
    [Route("api/user")]
    [ApiController]
    public class UserController : ControllerBase
	{
        public UserController()
		{
		}

        [HttpGet]
        public ActionResult<String> Users()
        {
            var items = "";

            if (items != null)
            {
                return Ok(items);
            }

            return NoContent();

        }

        [HttpPost]
        public ActionResult<String> Add()
        {
            var items = "";

            if (items != null)
            {
                return Ok(items);
            }

            return NoContent();
        }

        [HttpPost]
        public ActionResult<String> Update()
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

