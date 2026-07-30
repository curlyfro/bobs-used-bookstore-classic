using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Mvc;

namespace Bookstore.Web.Areas
{
    // [PORT-TODO: ASP.NET Core does not have AreaRegistration. Move the area route
    // configuration to Program.cs endpoint routing, e.g.:
    //   app.MapControllerRoute(
    //       name: "Admin_default",
    //       pattern: "Admin/{controller}/{action}/{id?}",
    //       defaults: new { action = "Index" })
    //       .RequireAuthorization();
    // Ensure controllers in the Admin area use the [Area("Admin")] attribute.]
    public static class AdminAreaRegistration
    {
        public static string AreaName => "Admin";
    }
}
