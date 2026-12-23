using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PipingServer.Core;
using PipingServer.Core.Options;
using PipingServer.Core.Pipes;
using PipingServer.Mvc.Attributes;
using PipingServer.Mvc.Binding.Binder;
using PipingServer.Mvc.Binding.Models;
using static PipingServer.Mvc.Pipe.Properties.Resources;

namespace PipingServer.Mvc.Pipe
{
    [Route("")]
    [ApiController]
    [RouteValueOnlyBinding]
    public class PipingController : ControllerBase
    {
        readonly IPipingStore Store;
        readonly PipingOptions Option;
        readonly ILogger<PipingController> Logger;
        public PipingController(IPipingStore Store, ILogger<PipingController> Logger, IOptions<PipingOptions> Options)
        {
            this.Store = Store;
            Option = Options.Value;
            this.Logger = Logger;
        }
        [HttpPut("/{**Path}")]
        [HttpPost("/{**Path}")]
        [DisableRequestSizeLimit]
        public async Task<IActionResult> Upload([ModelBinder(typeof(RequestKeyBinder))] RequestKey Key, SendData Sender)
        {
            if (GetValidateResult() is IActionResult ErrorResult)
                return ErrorResult;
            if (HttpContext.Request.Headers.ContainsKey("Content-Range"))
                return BadRequest($"[ERROR] Content-Range is not supported for now in {HttpContext.Request.Method}\n");
            var Token = HttpContext.RequestAborted;
            try
            {
                var Path = HttpContext.Request.Path + HttpContext.Request.QueryString;
                var Result = new PipelineStreamResult();
                var Send = await Store.GetSenderAsync(Key, Token);
                await Send.ConnectionAsync(Sender.GetResultAsync(), Result, Token);
                return Result;
            }
            catch (OperationCanceledException e)
            {
                if (Token.IsCancellationRequested)
                {
                    Logger.LogInformation(e.Message);
                    return BadRequest(string.Format(CancelMessage, e.Message));
                }
                Logger.LogInformation(ConnectionTimeout);
                return BadRequest(string.Format(TimeoutMessage, ConnectionTimeout));
            }
            catch (InvalidOperationException e)
            {
                Logger.LogError(e, UploadFail);
                return BadRequest(string.Format(ErrorMessage, e.Message));
            }
        }

        [HttpGet("/{**Path}")]
        public async Task<IActionResult> Download([ModelBinder(typeof(RequestKeyBinder))] RequestKey Key)
        {
            if (GetValidateResult() is IActionResult ErrorResult)
                return ErrorResult;
            if (HttpContext.Request.Headers.TryGetValue("Service-Worker", out var serviceWorker) && serviceWorker == "script")
                return BadRequest("[ERROR] Service Worker registration is rejected.\n");
            var Token = HttpContext.RequestAborted;
            try
            {
                var Path = HttpContext.Request.Path + HttpContext.Request.QueryString;
                var Result = new PipelineStreamResult();
                var Receive = await Store.GetReceiveAsync(Key, Token);
                await Receive.ConnectionAsync(Result, Token);
                return Result;
            }
            catch (OperationCanceledException e)
            {
                if (Token.IsCancellationRequested)
                    return BadRequest(string.Format(CancelMessage, e.Message));
                return BadRequest(string.Format(TimeoutMessage, ConnectionTimeout));
            }
            catch (InvalidOperationException e)
            {
                Logger.LogError(e, DownloadFail);
                return BadRequest(string.Format(ErrorMessage, e.Message));
            }
        }
        IActionResult? GetValidateResult()
        {
            if (!ModelState.IsValid)
            {
                if (!(ModelState.Values.FirstOrDefault(v => v.ValidationState == ModelValidationState.Invalid)?.Errors?.FirstOrDefault() is ModelError me))
                    return BadRequest();
                if (me?.Exception is Exception e)
                {
                    Logger.LogError(e, ValidateFail);
                    return BadRequest(string.Format(ErrorMessage, e.Message));
                }
                if (me?.ErrorMessage is string message)
                {
                    Logger.LogError(message, ValidateFail);
                    return BadRequest(string.Format(ErrorMessage, message));
                }
            }
            return null;
        }
        static readonly Dictionary<string, string> DefaultOptions = new Dictionary<string, string>
        {
            { "Access-Control-Allow-Origin", "*" },
            { "Access-Control-Allow-Methods", "GET, HEAD, POST, PUT, OPTIONS" },
            { "Access-Control-Allow-Headers", "Content-Type, Content-Disposition, X-Piping" },
            // Expose "Access-Control-Allow-Headers" for Web browser detecting X-Piping feature
            { "Access-Control-Expose-Headers", "Access-Control-Allow-Headers" },
            { "Access-Control-Max-Age", "86400" },
        };
        [HttpOptions("/")]
        [HttpOptions("/{**Path}")]
        public IActionResult Options()
        {
            var Response = HttpContext.Response;
            Response.StatusCode = 200;
            foreach (var kv in DefaultOptions)
                Response.Headers[kv.Key] = kv.Value;
            Response.Headers["Vary"] = "Access-Control-Request-Private-Network";
            // Private Network Access preflights
            if (HttpContext.Request.Headers.TryGetValue("Access-Control-Request-Private-Network", out var privateNetwork) && privateNetwork == "true")
                Response.Headers["Access-Control-Allow-Private-Network"] = "true";
            Response.ContentLength = 0;
            return new EmptyResult();
        }

        const string BadRequestMimeTypeFormat = "text/plain; charset={0}";
        protected ContentResult BadRequest(string Message)
        {
            var Content = this.Content(Message, string.Format(BadRequestMimeTypeFormat, Option.Encoding.WebName), Option.Encoding);
            Content.StatusCode = 400;
            return Content;
        }
    }
}
