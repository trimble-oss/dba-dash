using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Web;
using System.Windows.Forms;
using Azure.Core;
using DBADashSharedGUI;

namespace DBADashGUI.AgentJobs
{
    public partial class WebView2Wrapper : UserControl
    {
        public WebView2Wrapper()
        {
            InitializeComponent();
            lnkDownload.LinkColor = DashColors.LinkColor;
            lblNotice.ForeColor = DashColors.Fail;
        }

        public delegate void WebView2SetupCompleted();

        public event WebView2SetupCompleted SetupCompleted;

        /// <summary>The scheme of links into the app, such as dbadash://open?instance=SQL1.  Clicking one raises AppLinkRequested</summary>
        public const string AppLinkScheme = "dbadash";

        /// <summary>A link into the app was clicked.  The link isn't followed in the control; the handler gets the whole link</summary>
        public event Action<string> AppLinkRequested;

        /// <summary>True while <see cref="AppLinkRequested"/> is raised for a link opened as a new window (Ctrl+click, Shift+click or middle click)</summary>
        public bool AppLinkInNewWindow { get; private set; }

        public Microsoft.Web.WebView2.WinForms.WebView2 WebView2 { get; private set; }

        /// <summary>
        /// Run EnsureCoreWebView2Async.  If WebView2 runtime isn't installed a download link will be displayed.  Error will be re-thrown
        /// </summary>
        public async Task EnsureCoreWebView2WrapperAsync()
        {
            try
            {
                await WebView2.EnsureCoreWebView2Async(null);
            }
            catch (Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException)
            {
                pnlWebView2Required.Visible = true;
                WebView2.Visible = false;
                throw;
            }
            if (!_navigationHandlerAttached)
            {
                WebView2.CoreWebView2.NavigationStarting += CoreWebView2_NavigationStarting;
                WebView2.CoreWebView2.NewWindowRequested += CoreWebView2_NewWindowRequested;
                _navigationHandlerAttached = true;
            }
            pnlWebView2Required.Visible = false;
            WebView2.Visible = true;
        }

        private bool _navigationHandlerAttached;

        /// <summary>
        /// The content we render is generated from data read off monitored instances, so any link it
        /// contains is untrusted.  Keep navigation inside the control to the content we load ourselves
        /// (about:blank/data from NavigateToString, or the temp file when the HTML is too large) and
        /// send real web links to the user's default browser instead of following them in-frame.
        /// </summary>
        private void CoreWebView2_NavigationStarting(object sender, Microsoft.Web.WebView2.Core.CoreWebView2NavigationStartingEventArgs e)
        {
            var uri = e.Uri ?? string.Empty;
            if (uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            e.Cancel = true;
            OpenLink(uri, false);
        }

        /// <summary>
        /// A link opened as a new window, or by target="_blank".  It never gets a window of its own (a browser window the navigation rules
        /// above don't apply to); it's opened the same way as a click, as a new window where it's a link into the app.
        /// </summary>
        private void CoreWebView2_NewWindowRequested(object sender, Microsoft.Web.WebView2.Core.CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            OpenLink(e.Uri ?? string.Empty, true);
        }

        private void OpenLink(string uri, bool newWindow)
        {
            if (uri.StartsWith(AppLinkScheme + ":", StringComparison.OrdinalIgnoreCase))
            {
                AppLinkInNewWindow = newWindow;
                try
                {
                    AppLinkRequested?.Invoke(uri);
                }
                finally
                {
                    AppLinkInNewWindow = false;
                }
                return;
            }

            if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
                }
                catch (Exception)
                {
                    // Opening the link is best-effort; a blocked navigation is the important part.
                }
            }
        }

        private static string WebView2SetupTempPath => Path.Combine(Path.GetTempPath(), CommonShared.TempFilePrefix + "MicrosoftEdgeWebview2Setup.exe");

        /// <summary>
        /// Download & Install WebView2 runtime.  Fire Setup_Completed event when finished.
        /// </summary>
        private void InstallWebView2(object sender, LinkLabelLinkClickedEventArgs e)
        {
            var url = txtLink.Text;
            var path = WebView2SetupTempPath;
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                CommonShared.DownloadFile(path, url);
                var pSetup = System.Diagnostics.Process.Start(path);
                if (pSetup == null) return;
                pSetup.EnableRaisingEvents = true;
                pSetup.Exited += Setup_Completed;
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error downloading/running webview2 setup.", default, default, "Please setup manually from:\n" + url);
            }
        }

        private void Setup_Completed(object sender, EventArgs e)
        {
            SetupCompleted?.Invoke();
        }

        public async Task<bool> NavigateToLargeString(string html)
        {
            try
            {
                await EnsureCoreWebView2WrapperAsync();
            }
            catch (Exception)
            {
                return false;
            }
            try
            {
                WebView2.NavigateToString(html);
            }
            catch (Exception ex)
            {
                LoadHTMLFromDisk(ex, html); // NavigateToString might fail if size exceeds 2MB.  Try loading from disk instead.
            }

            return true;
        }

        // <summary>
        // Load HTML from disk instead of using NavigateToString.  Required if HTML is over 2MB.
        //</summary>
        private void LoadHTMLFromDisk(Exception ex, string html)
        {
            try
            {
                var tempFilePath = CommonShared.GetTempFilePath(".html"); // Generate a unique file.  Setting source to same file doesn't refresh
                File.WriteAllText(tempFilePath, html);
                WebView2.Source = new Uri(tempFilePath);
            }
            catch (Exception ex2)
            {
                WebView2.NavigateToString(
                    $"<html><body style='background-color:{DashColors.Fail.ToHexString()};color:#ffffff'>Error loading HTML:<br/>{HttpUtility.HtmlEncode(ex.ToString()) + "<br/>" + HttpUtility.HtmlEncode(ex2.ToString())}</body></html>");
            }
        }

        public async void CopyImageToClipboard()
        {
            var t = WebView2.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", "{}");
            var json = await t;
            var base64Image = JObject.Parse(json).Value<string>("data");
            var img = CommonShared.Base64StringAsImage(base64Image);
            Clipboard.SetImage(img);
        }
    }
}