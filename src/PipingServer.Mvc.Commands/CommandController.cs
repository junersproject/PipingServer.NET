using System;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PipingServer.Core.Options;

namespace PipingServer.Mvc.Commands
{
    [Route("")]
    [ApiController]
    public class CommandController : ControllerBase
    {
        readonly ILogger<CommandController> Logger;
        readonly PipingOptions Options;
        public CommandController(ILogger<CommandController> Logger, IOptions<PipingOptions> Options)
        {
            this.Logger = Logger;
            this.Options = Options.Value;
        }
        internal Version GetVersion() => new Version(Options.Version);
        /// <summary>
        /// ルートへのアクセス
        /// </summary>
        /// <returns></returns>
        [HttpGet(DefaultPath.Root)]
        public IActionResult Index() => Content(Properties.Resources.Index.Replace("${VERSION}", Options.Version), $"text/html; charset={Options.EncodingName}", Options.Encoding);
        /// <summary>
        /// ヘルプ
        /// </summary>
        /// <returns></returns>
        [HttpGet(DefaultPath.Help)]
        public IActionResult Help()
        {
            var Request = HttpContext.Request;
            var RequestBaseUri = $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
            HttpContext.Response.Headers["Access-Control-Allow-Origin"] = "*";
            return Content(GetHelpText(RequestBaseUri, GetVersion()), "text/plain", Options.Encoding);
        }
        internal static string GetHelpText(string url, Version version)
            => $@"Help for piping-server {version}
(Repository: https://github.com/nwtgck/piping-server)

======= Get  =======
curl {url}/mypath

======= Send =======
# Send a file
curl -T myfile {url}/mypath

# Send a text
echo 'hello!' | curl -T - {url}/mypath

# Send a directory (zip)
zip -q -r - ./mydir | curl -T - {url}/mypath

# Send a directory (tar.gz)
tar zfcp - ./mydir | curl -T - {url}/mypath

# Encryption
## Send
cat myfile | openssl aes-256-cbc | curl -T - {url}/mypath
## Get
curl {url}/mypath | openssl aes-256-cbc -d";
        /// <summary>
        /// バージョン情報
        /// </summary>
        /// <returns></returns>
        [HttpGet(DefaultPath.Version)]
        public IActionResult Version()
        {
            HttpContext.Response.Headers["Access-Control-Allow-Origin"] = "*";
            return Content(GetVersion().ToString() + "\n", "text/plain");
        }
        /// <summary>
        /// favicon
        /// </summary>
        /// <returns></returns>
        [HttpGet(DefaultPath.Favicon)]
        public IActionResult Favicon()
        {
            return StatusCode(204);
        }
        /// <summary>
        /// noscript ページ（本家にはあるが未実装。予約パスとしてパイプには使わせない）
        /// </summary>
        /// <returns></returns>
        [HttpGet(DefaultPath.Noscript)]
        public IActionResult Noscript()
        {
            return NotFound();
        }
        /// <summary>
        /// robot.txt
        /// </summary>
        /// <returns></returns>
        [HttpGet(DefaultPath.Robots)]
        public IActionResult Robots()
        {
            return NotFound();
        }
        /// <summary>
        /// エラーアクセスパターン
        /// </summary>
        /// <returns></returns>
        [HttpPost(DefaultPath.Root)]
        [HttpPut(DefaultPath.Root)]
        [HttpPost(DefaultPath.Noscript)]
        [HttpPut(DefaultPath.Noscript)]
        [HttpPost(DefaultPath.Version)]
        [HttpPut(DefaultPath.Version)]
        [HttpPost(DefaultPath.Favicon)]
        [HttpPut(DefaultPath.Favicon)]
        [HttpPost(DefaultPath.Robots)]
        [HttpPut(DefaultPath.Robots)]
        [HttpPost(DefaultPath.Help)]
        [HttpPut(DefaultPath.Help)]
        public IActionResult ErrorAccess()
        {
            var RelativeUri = HttpContext.Request.Path;
            HttpContext.Response.Headers["Access-Control-Allow-Origin"] = "*";
            var Message = $"Cannot send to the reserved path '{RelativeUri}'. (e.g. '/mypath123')";
            Logger.LogError(Message);
            return BadRequest($"[ERROR] {Message}\n");
        }
        protected IActionResult BadRequest(string Message)
        {
            var Content = this.Content(Message, $"text/plain; charset={Options.EncodingName}", Options.Encoding);
            Content.StatusCode = 400;
            return Content;
        }
    }
}
