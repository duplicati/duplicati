// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
// 
// Permission is hereby granted, free of charge, to any person obtaining a 
// copy of this software and associated documentation files (the "Software"), 
// to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, 
// and/or sell copies of the Software, and to permit persons to whom the 
// Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in 
// all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS 
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, 
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER 
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING 
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.

using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Duplicati.Library.Utility
{
    public static class UrlUtility
    {
        /// <summary>
        /// The file path to the system browser selected
        /// </summary>
        public static readonly string? SystemBrowser = null;

        /// <summary>
        /// A delegate for handing error messages
        /// </summary>
        /// <param name="errormessage">The message to display the error for</param>
        public delegate void ErrorHandlerDelegate(string errormessage);

        /// <summary>
        /// The errorhandler callback method
        /// </summary>
        public static ErrorHandlerDelegate? ErrorHandler;

        /// <summary>
        /// The first part of the name of the files that send the browser on to a url
        /// </summary>
        private const string REDIRECT_FILE_PREFIX = "duplicati-signin-";

        /// <summary>
        /// The extension of the files that send the browser on to a url
        /// </summary>
        private const string REDIRECT_FILE_EXTENSION = ".html";

        /// <summary>
        /// The time a redirect file is kept, which must be long enough for a browser to start and read it
        /// </summary>
        private static readonly TimeSpan REDIRECT_FILE_LIFETIME = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Opens the given URL in a browser
        /// </summary>
        /// <param name="url">The url to open, must start with http:// or https://</param>
        public static void OpenURL(string url, string? browserprogram = null)
        {
            if (!url.StartsWith("http://", StringComparison.Ordinal) && !url.StartsWith("https://", StringComparison.Ordinal))
                throw new Exception("Malformed URL");

            Launch(url, browserprogram, url, false);
        }

        /// <summary>
        /// Opens the given URL in a browser, without passing the URL as an argument to another program.
        /// The arguments of a program can be read by other users of the machine, so a URL with a secret in it
        /// is written to a file only the current user can read, and the browser is asked to open that file.
        /// </summary>
        /// <param name="url">The url to open, must start with http:// or https://</param>
        /// <param name="browserprogram">The browser to use, or an empty value to use the default browser</param>
        public static void OpenURLWithSecret(string url, string browserprogram)
        {
            if (!url.StartsWith("http://", StringComparison.Ordinal) && !url.StartsWith("https://", StringComparison.Ordinal))
                throw new Exception("Malformed URL");

            // The part of the url that is safe to show and to pass as an argument
            var urlWithoutSecret = new Uri(url).GetLeftPart(UriPartial.Path);

            string redirectFile;
            try
            {
                redirectFile = CreateRedirectFile(url);
            }
            catch
            {
                // Without the file, the user has to sign in by hand
                Launch(urlWithoutSecret, browserprogram, urlWithoutSecret, false);
                return;
            }

            Launch(new Uri(redirectFile).AbsoluteUri, browserprogram, urlWithoutSecret, true);
        }

        /// <summary>
        /// Gets the folder to place redirect files in
        /// </summary>
        /// <returns>The folder path</returns>
        private static string GetRedirectFileFolder()
        {
            // On Linux, browsers installed as snap packages have their own temporary folder,
            // and can only read the files in the home folder that are not hidden
            if (OperatingSystem.IsLinux())
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
                    return home;
            }

            // On Windows and MacOS the temporary folder belongs to the user
            return Path.GetTempPath();
        }

        /// <summary>
        /// Creates a file that only the current user can read, which sends the browser on to the url
        /// </summary>
        /// <param name="url">The url to send the browser to</param>
        /// <returns>The path to the file</returns>
        private static string CreateRedirectFile(string url)
        {
            var folder = GetRedirectFileFolder();
            RemoveOldRedirectFiles(folder);

            // The name cannot be guessed, and the file must not exist, so nobody can prepare a file or a link in its place
            var path = Path.Combine(folder, REDIRECT_FILE_PREFIX + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant() + REDIRECT_FILE_EXTENSION);
            var options = new FileStreamOptions()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };

            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            // The json encoding also escapes the characters that have a meaning in html,
            // and the replace keeps the address of the file out of the browser history
            var content =
                "<!DOCTYPE html>\n<html>\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"referrer\" content=\"no-referrer\">\n<title>Duplicati</title>\n"
                + "<script>window.location.replace(" + JsonSerializer.Serialize(url) + ");</script>\n"
                + "</head>\n<body>\n<noscript><a href=\"" + WebUtility.HtmlEncode(url) + "\">Open Duplicati</a></noscript>\n</body>\n</html>\n";

            using (var fs = new FileStream(path, options))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                sw.Write(content);

            Task.Delay(REDIRECT_FILE_LIFETIME).ContinueWith(_ =>
            {
                try { File.Delete(path); }
                catch { }
            });

            return path;
        }

        /// <summary>
        /// Removes the redirect files that were left behind, because the program stopped before it removed them
        /// </summary>
        /// <param name="folder">The folder with the redirect files</param>
        private static void RemoveOldRedirectFiles(string folder)
        {
            try
            {
                var limit = DateTime.UtcNow - REDIRECT_FILE_LIFETIME - REDIRECT_FILE_LIFETIME;
                foreach (var file in Directory.EnumerateFiles(folder, REDIRECT_FILE_PREFIX + "*" + REDIRECT_FILE_EXTENSION, SearchOption.TopDirectoryOnly))
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < limit)
                            File.Delete(file);
                    }
                    catch
                    {
                    }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Asks a browser to open the target
        /// </summary>
        /// <param name="target">The url to open</param>
        /// <param name="browserprogram">The browser to use, or an empty value to use the default browser</param>
        /// <param name="manualUrl">The url to show to the user, if the browser cannot be started</param>
        /// <param name="isFile">A flag indicating if the target is a file, and not a web address</param>
        private static void Launch(string target, string? browserprogram, string manualUrl, bool isFile)
        {
            if (string.IsNullOrWhiteSpace(browserprogram))
                browserprogram = SystemBrowser;

            //Fallback is to just show the window in a browser
            if (OperatingSystem.IsMacOS())
            {
                try
                {
                    var cmd = string.IsNullOrWhiteSpace(browserprogram) ? "open" : browserprogram;
                    System.Diagnostics.Process.Start(cmd, "\"" + target + "\"");
                }
                catch
                {
                    if (ErrorHandler != null)
                        ErrorHandler(string.Format("Unable to open a browser window, please manually visit: \r\n{0}", manualUrl));
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                try
                {
                    var apps = new string?[] { browserprogram, "xdg-open", "chromium-browser", "google-chrome", "firefox", "mozilla", "konqueror", "netscape", "opera", "epiphany" };
                    foreach (var n in apps)
                        if (!string.IsNullOrWhiteSpace(n) && Duplicati.Library.Utility.Utility.Which(n))
                        {
                            System.Diagnostics.Process.Start(n, "\"" + target + "\"");
                            return;
                        }

                    if (ErrorHandler != null)
                        ErrorHandler("No suitable browser found, try installing \"xdg-open\"");

                    Console.WriteLine("No suitable browser found, try installing \"xdg-open\"");
                }
                catch
                {
                    if (ErrorHandler != null)
                        ErrorHandler(string.Format("Unable to open a browser window, please manually visit: \r\n{0}", manualUrl));
                }
            }
            else if (OperatingSystem.IsWindows())
            {
                LaunchWindows(target, browserprogram, manualUrl, isFile);
            }
            else
            {
                throw new NotSupportedException("Unsupported Operating System");
            }
        }

        /// <summary>
        /// Asks a browser to open the target
        /// </summary>
        /// <param name="target">The url to open</param>
        /// <param name="browserprogram">The browser to use, or an empty value to use the default browser</param>
        /// <param name="manualUrl">The url to show to the user, if the browser cannot be started</param>
        /// <param name="isFile">A flag indicating if the target is a file, and not a web address</param>
        [SupportedOSPlatform("windows")]
        private static void LaunchWindows(string target, string? browserprogram, string manualUrl, bool isFile)
        {
            try
            {
                // A file is opened by the program chosen for the file type, which is not always the browser,
                // so the file is handed to the program chosen for web addresses
                if (string.IsNullOrEmpty(browserprogram) && isFile)
                    browserprogram = GetDefaultBrowserWindows();

                if (string.IsNullOrEmpty(browserprogram))
                {
                    try
                    {
                        System.Diagnostics.Process process = new System.Diagnostics.Process();
                        process.StartInfo.FileName = target;
                        process.StartInfo.UseShellExecute = true;
                        process.Start();
                    }
                    catch
                    {
                        //The straightforward method gives an error: "The requested lookup key was not found in any active activation context"
                        System.Diagnostics.Process process = new System.Diagnostics.Process();
                        process.StartInfo.FileName = "rundll32.exe";
                        process.StartInfo.Arguments = "url.dll,FileProtocolHandler " + target;
                        process.StartInfo.UseShellExecute = true;
                        process.Start();
                    }
                }
                else
                {
                    System.Diagnostics.Process process = new System.Diagnostics.Process();
                    process.StartInfo.FileName = browserprogram;
                    process.StartInfo.Arguments = target;
                    process.StartInfo.UseShellExecute = true;
                    process.Start();
                }

            }
            catch
            {
                if (ErrorHandler != null)
                    ErrorHandler(string.Format("Unable to open a browser window, please manually visit: \r\n{0}", manualUrl));
            }

        }

        /// <summary>
        /// The value that asks for the path to the program of an association
        /// </summary>
        private const int ASSOCSTR_EXECUTABLE = 2;

        /// <summary>
        /// Looks up a string for a file type or url scheme
        /// </summary>
        [SupportedOSPlatform("windows")]
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int AssocQueryStringW(int flags, int str, string pszAssoc, string pszExtra, [Out] StringBuilder pszOut, ref uint pcchOut);

        /// <summary>
        /// Finds the program that opens web addresses
        /// </summary>
        /// <returns>The path to the program, or <c>null</c> if it is not found</returns>
        [SupportedOSPlatform("windows")]
        private static string? GetDefaultBrowserWindows()
        {
            try
            {
                var length = 1024u;
                var buffer = new StringBuilder((int)length);
                if (AssocQueryStringW(0, ASSOCSTR_EXECUTABLE, "http", "open", buffer, ref length) != 0)
                    return null;

                var path = buffer.ToString();
                return File.Exists(path) ? path : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
