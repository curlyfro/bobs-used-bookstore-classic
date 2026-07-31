using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

using BobsBookstoreClassic.Data;

namespace Bookstore.Web.Controllers
{
    // The global AuthorizeFilter registered in Program.cs makes authentication the default for
    // every action. This controller is the sign-in and sign-out entry point, so it must stay
    // reachable anonymously: an unauthenticated user is the only one who ever follows the
    // "Log in" link to /Authentication/Login. Without this attribute the filter denies that
    // request and issues a challenge for the very sign-in flow the user is trying to start.
    // Local mode hides the defect because LocalAuthenticationMiddleware short-circuits
    // /Authentication/Login before MVC ever runs, so the filter is never evaluated there.
    [AllowAnonymous]
    public class AuthenticationController : Controller
    {
        private readonly IBookstoreConfiguration _bookstoreConfiguration;

        public AuthenticationController(IBookstoreConfiguration bookstoreConfiguration)
        {
            _bookstoreConfiguration = bookstoreConfiguration;
        }

        public IActionResult Login(string redirectUri = null)
        {
            if (string.IsNullOrWhiteSpace(redirectUri))
                return RedirectToAction("Index", "Home");
            return Redirect(redirectUri);
        }

        public IActionResult LogOut()
        {
            return _bookstoreConfiguration.GetSetting("Services/Authentication") == "aws" ? CognitoSignOut() : LocalSignOut();
        }

        private IActionResult LocalSignOut()
        {
            if (Request.Cookies.ContainsKey("LocalAuthentication"))
            {
                Response.Cookies.Delete("LocalAuthentication");
            }

            return RedirectToAction("Index", "Home");
        }

        private IActionResult CognitoSignOut()
        {
            if (Request.Cookies.ContainsKey(".AspNet.Cookies"))
            {
                Response.Cookies.Delete(".AspNet.Cookies");
            }

            var domain = _bookstoreConfiguration.GetSetting("Authentication/Cognito/CognitoDomain");
            var clientId = _bookstoreConfiguration.GetSetting("Authentication/Cognito/LocalClientId");
            var logoutUri = $"{Request.Scheme}://{Request.Host}/";
            return Redirect($"{domain}/logout?client_id={clientId}&logout_uri={logoutUri}");
        }
    }
}
