using System;
using System.Net;

namespace PipingServer.AspNetCore.Internal
{
    /// <summary>Minimal index / noscript / help pages, shaped after upstream.</summary>
    internal static class Pages
    {
        public static string Help(string url, string version) =>
            $"""
            Help for Piping Server {version}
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
            curl {url}/mypath | openssl aes-256-cbc -d

            """.Replace("\r\n", "\n");

        public static string Index(string version, string mountPath) =>
            $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="UTF-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Piping Server</title>
            <style>body{font-family:sans-serif;margin:1em}h3{margin-top:2em;margin-bottom:0.5em}</style>
            </head>
            <body>
            <h1>Piping Server</h1>
            <span>{{WebUtility.HtmlEncode(version)}}</span>
            <p>Streaming Data Transfer Server over HTTP/HTTPS</p>
            <h3>Step 1: Choose a file or text</h3>
            <input type="checkbox" id="text_mode" onchange="toggleInputMode()">: <b>Text mode</b><br><br>
            <input type="file" id="file_input">
            <textarea id="text_input" placeholder="Input text" cols="30" rows="10" style="display:none"></textarea>
            <br>
            <h3>Step 2: Write your secret path</h3>
            (e.g. "abcd1234", "mysecret.png")<br>
            <input id="secret_path" placeholder="Secret path" size="50"><br>
            <h3>Step 3: Click the send button</h3>
            <button onclick="send()">Send</button><br>
            <progress id="progress_bar" value="0" max="100" style="display:none"></progress><br>
            <div id="message"></div>
            <hr>
            <a href="{{mountPath}}/noscript">Transfer without JavaScript</a><br>
            <a href="https://github.com/nwtgck/piping-server#readme">Command-line usage</a><br>
            <script>
            function toggleInputMode(){
              var text=document.getElementById('text_mode').checked;
              document.getElementById('file_input').style.display=text?'none':'';
              document.getElementById('text_input').style.display=text?'':'none';
            }
            function send(){
              var textMode=document.getElementById('text_mode').checked;
              var body=textMode?document.getElementById('text_input').value:document.getElementById('file_input').files[0];
              var path=location.pathname.replace(/\/$/,'')+'/'+document.getElementById('secret_path').value.replace(/^\/+/, '');
              var xhr=new XMLHttpRequest();
              xhr.open('POST',path,true);
              if(!textMode&&body&&body.type===''){xhr.setRequestHeader('Content-Type','application/octet-stream');}
              var bar=document.getElementById('progress_bar');
              var message=document.getElementById('message');
              xhr.upload.onprogress=function(e){
                bar.style.display='';
                if(e.lengthComputable){bar.value=e.loaded/e.total*100;}
                message.innerText=e.loaded+'B';
              };
              xhr.onload=function(){message.innerText=xhr.responseText;};
              xhr.onerror=function(){message.innerText='Upload error';};
              xhr.send(body);
            }
            </script>
            </body>
            </html>
            """;

        public static string Noscript(string version, string mountPath, string path, string mode, string styleNonce)
        {
            var textMode = mode == "text";
            path = path.TrimStart('/');
            var pathFilled = path.Length > 0;
            var escapedPath = WebUtility.HtmlEncode(path);
            var action = pathFilled ? " action=\"" + mountPath + "/" + escapedPath + "\"" : string.Empty;
            var disabled = pathFilled ? string.Empty : " disabled";
            var input = textMode
                ? $"""
                    <h3>Step 2: Input text</h3>
                    <textarea name="input_text" cols="30" rows="10"{disabled} placeholder="{(pathFilled ? string.Empty : "Fill in the path above first")}"></textarea>
                    """
                : $"""
                    <h3>Step 2: Choose a file</h3>
                    <input type="file" name="input_file"{disabled}>
                    """;
            return $$"""
                <!DOCTYPE html>
                <html lang="en">
                <head>
                <meta charset="UTF-8">
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <title>File transfer without JavaScript</title>
                <style nonce="{{styleNonce}}">body{font-family:sans-serif}h3{margin-top:2em;margin-bottom:0.5em}</style>
                </head>
                <body>
                <h2>File transfer without JavaScript</h2>
                <form method="GET">
                <h3>Step 1: Specify path and mode</h3>
                <input name="path" value="{{escapedPath}}" size="30" placeholder='e.g. "abc123", "myimg.png"'>
                <input type="submit" value="Apply"><br>
                <input type="radio" name="mode" value="file"{{(textMode ? string.Empty : " checked")}}>File
                <input type="radio" name="mode" value="text"{{(textMode ? " checked" : string.Empty)}}>Text<br>
                </form>
                <form method="POST"{{action}} enctype="multipart/form-data">
                {{input}}
                <h3>Step 3: Send</h3>
                <input type="submit" value="Send"{{disabled}}>
                </form>
                <hr>
                Version {{WebUtility.HtmlEncode(version)}}<br>
                Piping Server: <a href="https://github.com/nwtgck/piping-server">https://github.com/nwtgck/piping-server</a><br>
                <a href="{{mountPath}}/">Top page</a><br>
                </body>
                </html>
                """;
        }
    }
}
