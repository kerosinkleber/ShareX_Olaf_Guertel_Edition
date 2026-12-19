#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using ShareX.HelpersLib;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX
{
    /// <summary>Adds screenshots to the drafts of Hirn³ - a digital knowledge base by Olaf Guertel, a web app running on this computer.</summary>
    public static class ResearchToolSender
    {
        private static readonly HttpClient client = new HttpClient(new SocketsHttpHandler()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
            // The tool closes the connection after each answer; reusing it makes the next request fail.
            DefaultRequestHeaders = { ConnectionClose = true }
        };

        // One screenshot at a time: the tool must not be started twice, and it accepts only a few waiting connections.
        private static readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);

        /// <summary>Reads the file before returning, because a later task can delete it. Sends it in the background.</summary>
        public static void SendFile(string filePath, string toolURL, string toolFolder)
        {
            byte[] data = File.ReadAllBytes(filePath);
            string fileName = Path.GetFileName(filePath);

            Task.Run(async () =>
            {
                await sendLock.WaitAsync();

                try
                {
                    Uri baseURL = ParseToolURL(toolURL);
                    string page = await GetPageAsync(baseURL, toolFolder);
                    string draft = await SendAsync(baseURL, page, data, fileName);
                    DebugHelper.WriteLine($"Image sent to Hirn³: {fileName} (draft {draft})");
                    ShowNotification("Added to drafts, not reviewed yet. Click to open Hirn³.", baseURL.AbsoluteUri, filePath);
                }
                catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConnectionError)
                {
                    DebugHelper.WriteLine($"Image not sent, Hirn³ is not running at {toolURL}: {filePath}");
                    ShowNotification("Not sent: Hirn³ is not running.");
                }
                catch (Exception e)
                {
                    DebugHelper.WriteException(e, "Image not sent to Hirn³: " + filePath);
                    ShowNotification("Not sent: " + e.Message);
                }
                finally
                {
                    sendLock.Release();
                }
            });
        }

        /// <summary>Only addresses on this computer are accepted, so a screenshot can't be sent elsewhere by a wrong setting.</summary>
        public static Uri ParseToolURL(string toolURL)
        {
            if (!Uri.TryCreate(toolURL?.Trim(), UriKind.Absolute, out Uri url) || url.Scheme != Uri.UriSchemeHttp || !url.IsLoopback)
            {
                throw new InvalidOperationException("the Hirn³ address must be on this computer, like http://127.0.0.1:8765/");
            }

            return new Uri(url.GetLeftPart(UriPartial.Authority) + "/");
        }

        /// <summary>Reads the tool's page. If the tool is not running, it is first started without a window. It keeps running when ShareX closes.</summary>
        private static async Task<string> GetPageAsync(Uri baseURL, string toolFolder)
        {
            try
            {
                return await client.GetStringAsync(baseURL);
            }
            catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConnectionError &&
                !string.IsNullOrWhiteSpace(toolFolder) && File.Exists(Path.Combine(toolFolder, "app.py")))
            {
            }

            DebugHelper.WriteLine("Starting Hirn³: " + toolFolder);
            ShowNotification("Starting Hirn³...");

            ProcessStartInfo startInfo = new ProcessStartInfo("python")
            {
                WorkingDirectory = toolFolder,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("app.py");
            startInfo.ArgumentList.Add("--no-open");
            startInfo.ArgumentList.Add("--port");
            startInfo.ArgumentList.Add(baseURL.Port.ToString());

            using (Process process = Process.Start(startInfo))
            {
                Stopwatch timer = Stopwatch.StartNew();

                while (true)
                {
                    try
                    {
                        return await client.GetStringAsync(baseURL);
                    }
                    catch (HttpRequestException e) when (e.StatusCode == null)
                    {
                    }

                    if (process.HasExited)
                    {
                        throw new InvalidOperationException($"Hirn³ stopped while starting (code {process.ExitCode}).");
                    }

                    if (timer.Elapsed.TotalSeconds > 60)
                    {
                        throw new InvalidOperationException("Hirn³ did not start within a minute.");
                    }

                    await Task.Delay(300);
                }
            }
        }

        public static async Task<string> SendAsync(Uri baseURL, string page, byte[] data, string fileName)
        {
            // The tool accepts writes only with the token of its page, which is new each time the tool starts.
            string token = Regex.Match(page, "<meta name=\"rb-token\" content=\"([^\"]+)\"").Groups[1].Value;

            if (string.IsNullOrEmpty(token))
            {
                throw new InvalidOperationException("another program answered at " + baseURL);
            }

            ByteArrayContent image = new ByteArrayContent(data);
            image.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            string id = await PostAsync(new Uri(baseURL, "api/inbox/upload?name=" + Uri.EscapeDataString(fileName)), token, image, true);

            try
            {
                // Same second step as in the tool's own page: source lookup and agent check, which run there in the background.
                await PostAsync(new Uri(baseURL, "api/inbox/process"), token,
                    new StringContent(JsonSerializer.Serialize(new { id }), Encoding.UTF8, "application/json"), false);
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e, "Hirn³ has the image, but its check could not be started.");
            }

            return id;
        }

        private static async Task<string> PostAsync(Uri url, string token, HttpContent content, bool returnID)
        {
            using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content })
            {
                request.Headers.Add("X-RB-Token", token);

                using (HttpResponseMessage response = await client.SendAsync(request))
                {
                    string text = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException(GetValue(text, "error") ?? $"Hirn³ answered {(int)response.StatusCode}");
                    }

                    return returnID ? GetValue(text, "id") ?? throw new InvalidOperationException("unexpected answer from Hirn³") : null;
                }
            }
        }

        private static string GetValue(string json, string name)
        {
            try
            {
                using (JsonDocument document = JsonDocument.Parse(json))
                {
                    return document.RootElement.GetProperty(name).GetString();
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
            {
                return null;
            }
        }

        private static void ShowNotification(string text, string url = null, string filePath = null)
        {
            TaskHelpers.ShowNotificationTip(text, "Hirn³", url: url, filePath: filePath);
        }
    }
}
