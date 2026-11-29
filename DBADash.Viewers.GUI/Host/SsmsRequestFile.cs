using DBADashGUI.ShellIntegration;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace DBADashGUI.Viewers
{
    /// <summary>
    /// Reads the DPAPI-protected files the SSMS extension writes when it hands over a connection along with what to open
    /// - a live plan to follow (<see cref="LivePlanRequestFile"/>), or a plan whose tables can be scripted
    /// (<see cref="PlanRequestFile"/>).<br/>
    /// Only a file the extension wrote is accepted - in %TEMP%, named as it names them, recent, and protected for this
    /// user with the file's own entropy: the file says where to connect, so one from anywhere else could send this user's
    /// Windows credentials to a server of someone else's choosing.  The file is deleted once read, whether or not it could
    /// be, as it may hold a protected password.
    /// </summary>
    internal static class SsmsRequestFile
    {
        // The extension launches the app straight after writing the file. Anything older wasn't meant for now.
        private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

        /// <param name="path">The file.</param>
        /// <param name="fileEntropy">The entropy the extension protected the whole file with.</param>
        /// <param name="maxLength">The largest file that is read: anything bigger isn't one, and isn't read into memory to find out.</param>
        /// <param name="kind">What it is, for messages - "live plan request".</param>
        public static XDocument ReadAndDelete(string path, byte[] fileEntropy, long maxLength, string kind)
        {
            if (!SsmsExtensionInstaller.IsFromExtension(path))
            {
                throw new InvalidOperationException($"{Capitalise(kind)}s are only accepted from the DBA Dash SSMS extension.");
            }

            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > MaxAge)
                {
                    throw new InvalidOperationException($"This {kind} has expired.  Open it from SSMS again.");
                }

                if (new FileInfo(path).Length > maxLength) throw new InvalidDataException($"Not a DBA Dash {kind}.");

                return Unprotect(File.ReadAllBytes(path), fileEntropy, kind);
            }
            finally
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    // The extension sweeps its old temp files too.
                }
            }
        }

        /// <summary>
        /// The file's XML, from its DPAPI-protected bytes - wiped once parsed.  A file that isn't protected for this user
        /// with this entropy - one written by an older extension, by another user, or not by the extension at all -
        /// doesn't decrypt, and is refused.
        /// </summary>
        private static XDocument Unprotect(byte[] protectedFile, byte[] fileEntropy, string kind)
        {
            byte[] plain = null;
            try
            {
                plain = ProtectedData.Unprotect(protectedFile, fileEntropy, DataProtectionScope.CurrentUser);
                using var stream = new MemoryStream(plain, writable: false);
                // XDocument.Load's reader prohibits DTDs, so the XML can't pull in anything else.
                return XDocument.Load(stream);
            }
            catch (CryptographicException ex)
            {
                throw new InvalidDataException($"This {kind} could not be read.  It can only be read by the Windows user who opened it from SSMS, with the same version of the SSMS extension as DBA Dash.", ex);
            }
            finally
            {
                if (plain != null) CryptographicOperations.ZeroMemory(plain);
            }
        }

        /// <summary>
        /// A password protected again inside the file, straight into a read-only SecureString - what SqlCredential takes -
        /// rather than a string, and the decrypted bytes and characters wiped once copied.  Null for none.
        /// </summary>
        public static SecureString UnprotectPassword(string protectedPassword, byte[] entropy, string kind)
        {
            if (string.IsNullOrEmpty(protectedPassword)) return null;

            byte[] bytes = null;
            char[] chars = null;
            try
            {
                bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedPassword), entropy, DataProtectionScope.CurrentUser);
                chars = Encoding.UTF8.GetChars(bytes);

                var password = new SecureString();
                foreach (var c in chars) password.AppendChar(c);
                password.MakeReadOnly();
                return password;
            }
            catch (CryptographicException ex)
            {
                throw new InvalidDataException($"The {kind}'s password could not be read.  It can only be read by the Windows user who opened it from SSMS.", ex);
            }
            finally
            {
                if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
                if (chars != null) Array.Clear(chars);
            }
        }

        private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }
}
