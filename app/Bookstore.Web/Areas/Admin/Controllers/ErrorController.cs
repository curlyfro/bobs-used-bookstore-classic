using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Bookstore.Web.Areas.Admin.Controllers
{
    [AllowAnonymous]
    public class ErrorController : AdminAreaControllerBase
    {
        [Route("/Error/Index/{code:int}")]
        public IActionResult Index(int code)
        {
            //var exception = HttpContext.Features.Get<IExceptionHandlerPathFeature>();
            //ViewData["Path"] = exception?.Path;
            //ViewData["StatusCode"] = code;
            return View();
        }

        [Route("/error")]
        public IActionResult Support()
        {
            //var exception = HttpContext.Features.Get<IExceptionHandlerPathFeature>();
            //ViewData["Path"] = exception?.Path;
            //var error = Problem();
            //ViewData["StatusCode"] = error.StatusCode;
            return View("~/Views/Error/Index.cshtml");
        }
    }
}
