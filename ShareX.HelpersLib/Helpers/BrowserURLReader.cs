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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace ShareX.HelpersLib
{
    /// <summary>Reads the URL of the active tab of a browser window by using UI Automation.</summary>
    public static class BrowserURLReader
    {
        private const int MaxURLLength = 8192;

        private static readonly HashSet<string> browserProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "brave", "chrome", "chromium", "msedge", "vivaldi", "opera", "firefox", "librewolf", "waterfox", "zen"
        };

        // UI Automation calls can fail if several threads make their first call at the same time.
        private static readonly object automationLock = new object();

        private static readonly string[] browserClassNames = { "Chrome_WidgetWin_", "MozillaWindowClass" };

        public static bool IsBrowserWindow(IntPtr handle)
        {
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            // The class name is much cheaper to get than the process name, so it is checked first.
            WindowInfo windowInfo = new WindowInfo(handle);
            string className = windowInfo.ClassName;

            if (string.IsNullOrEmpty(className) || !browserClassNames.Any(x => className.StartsWith(x, StringComparison.Ordinal)))
            {
                return false;
            }

            string processName = windowInfo.ProcessName;
            return !string.IsNullOrEmpty(processName) && browserProcessNames.Contains(processName);
        }

        /// <summary>Returns null if the window is not a browser or the URL is not available.</summary>
        public static string GetURL(IntPtr handle)
        {
            try
            {
                if (!IsBrowserWindow(handle))
                {
                    return null;
                }

                lock (automationLock)
                {
                    return ReadURL(handle);
                }
            }
            catch (Exception e)
            {
                // The window can close or stop responding at any time.
                DebugHelper.WriteLine("Unable to read browser URL: " + e.Message);
                return null;
            }
        }

        private static string ReadURL(IntPtr handle)
        {
            AutomationElement window = AutomationElement.FromHandle(handle);

            // The page itself has the complete URL, also when the address bar is hidden, shortened or being edited.
            // Pages of completely covered windows are not available, so the address bar is used for them.
            AutomationElement document = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));

            return NormalizeURL(GetValue(document)) ?? GetAddressBarURL(window);
        }

        private static string GetAddressBarURL(AutomationElement window)
        {
            AutomationElement addressBar = window.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new OrCondition(
                    new PropertyCondition(AutomationElement.ClassNameProperty, "BraveOmniboxViewViews"),
                    new PropertyCondition(AutomationElement.ClassNameProperty, "OmniboxViewViews"),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "urlbar-input"))));

            // While the address bar is focused it can contain text that is still being typed.
            if (addressBar == null || addressBar.Current.HasKeyboardFocus)
            {
                return null;
            }

            string text = GetValue(addressBar)?.Trim();

            if (string.IsNullOrEmpty(text) || text.Any(char.IsWhiteSpace))
            {
                return null;
            }

            if (!text.Contains("://"))
            {
                string host = text.Split('/', '?', '#')[0];

                if (!host.Contains('.') && !host.StartsWith("localhost", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                // Browsers hide the scheme of secure pages.
                text = "https://" + text;
            }

            return NormalizeURL(text);
        }

        private static string GetValue(AutomationElement element)
        {
            if (element != null && element.TryGetCurrentPattern(ValuePattern.Pattern, out object pattern))
            {
                return ((ValuePattern)pattern).Current.Value;
            }

            return null;
        }

        /// <summary>Accepts only web pages, and removes the user name and password from the URL.</summary>
        public static string NormalizeURL(string url)
        {
            if (string.IsNullOrEmpty(url) || url.Length > MaxURLLength || !Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(uri.Host))
            {
                return null;
            }

            return string.IsNullOrEmpty(uri.UserInfo) ? url : url.Replace(uri.UserInfo + "@", "");
        }

        public static string RemoveQuery(string url)
        {
            int index = url?.IndexOfAny(new[] { '?', '#' }) ?? -1;
            return index >= 0 ? url.Substring(0, index) : url;
        }

        public static string GetHost(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ? uri.Host : "";
        }

        /// <summary>Makes a readable file name part, e.g. "example.com_page_id_1".</summary>
        public static string ToFileName(string url)
        {
            int schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
            StringBuilder sb = new StringBuilder();

            foreach (char c in schemeEnd >= 0 ? url.Substring(schemeEnd + 3) : url)
            {
                if (char.IsLetterOrDigit(c) || c == '.' || c == '-')
                {
                    sb.Append(c);
                }
                else if (sb.Length > 0 && sb[sb.Length - 1] != '_')
                {
                    sb.Append('_');
                }
            }

            return sb.ToString().Trim('_', '.');
        }
    }

    /// <summary>
    /// Reads the URLs of all visible browser windows in the background, so the URL of the captured window is the one
    /// from the moment the capture started, even if the page changes while a region is being selected.
    /// </summary>
    public class BrowserURLSnapshot
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1.5);

        private readonly Task<Dictionary<IntPtr, Task<string>>> windows;

        public BrowserURLSnapshot()
        {
            windows = Task.Run(() =>
            {
                List<IntPtr> handles = new List<IntPtr>();

                NativeMethods.EnumWindows((handle, _) =>
                {
                    if (NativeMethods.IsWindowVisible(handle) && !NativeMethods.IsIconic(handle) &&
                        !NativeMethods.IsWindowCloaked(handle) && BrowserURLReader.IsBrowserWindow(handle))
                    {
                        handles.Add(handle);
                    }

                    return true;
                }, IntPtr.Zero);

                return handles.ToDictionary(handle => handle, handle => Task.Run(() => BrowserURLReader.GetURL(handle)));
            });
        }

        public async Task<string> GetURLAsync(IntPtr handle)
        {
            try
            {
                return await ReadAsync(handle).WaitAsync(Timeout);
            }
            catch (Exception e)
            {
                DebugHelper.WriteLine("Unable to read browser URL: " + e.Message);
                return null;
            }
        }

        private async Task<string> ReadAsync(IntPtr handle)
        {
            Dictionary<IntPtr, Task<string>> urls = await windows;

            // A minimized window is restored by the capture, so it is missing from the snapshot.
            return await (urls.TryGetValue(handle, out Task<string> url) ? url : Task.Run(() => BrowserURLReader.GetURL(handle)));
        }
    }
}
