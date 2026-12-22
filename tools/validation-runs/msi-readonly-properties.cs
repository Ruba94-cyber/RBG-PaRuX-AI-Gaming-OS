using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PaRuX.Validation
{
    // Open only the Property table. No installer session, actions, or writes.
    public static class MsiReadOnlyProperties
    {
        public static string[] Read(string path) { return ReadCore(path, false); }

        public static string[] ReadWithProductCode(string path) { return ReadCore(path, true); }

        private static string[] ReadCore(string path, bool includeProductCode)
        {
            uint database;
            RequireSuccess(MsiOpenDatabaseW(path, IntPtr.Zero, out database)); // MSIDBOPEN_READONLY
            try
            {
                string version = ReadProperty(database, "ProductVersion");
                string family = ReadProperty(database, "UpgradeCode");
                return includeProductCode
                    ? new[] { version, family, ReadProperty(database, "ProductCode") }
                    : new[] { version, family };
            }
            finally { MsiCloseHandle(database); }
        }

        // Queries one explicit product for this Windows Installer observer.
        // Never creates a product session, enumerates products, or repairs MSI.
        public static int QueryProductState(string productCode)
        {
            Guid code;
            if (!Guid.TryParseExact(productCode, "B", out code) || code == Guid.Empty)
                throw new InvalidDataException("A canonical nonzero MSI ProductCode is required.");
            return MsiQueryProductStateW(code.ToString("B").ToUpperInvariant());
        }

        private static string ReadProperty(uint database, string property)
        {
            uint view;
            var query = "SELECT `Value` FROM `Property` WHERE `Property` = '" + property + "'";
            RequireSuccess(MsiDatabaseOpenViewW(database, query, out view));
            try
            {
                RequireSuccess(MsiViewExecute(view, 0));
                uint record;
                RequireSuccess(MsiViewFetch(view, out record));
                string result;
                try
                {
                    uint length = 64;
                    var value = new StringBuilder(64);
                    RequireSuccess(MsiRecordGetStringW(record, 1, value, ref length));
                    result = value.ToString();
                }
                finally { MsiCloseHandle(record); }

                uint extra;
                uint status = MsiViewFetch(view, out extra);
                if (status == 0) MsiCloseHandle(extra);
                if (status != 259) // ERROR_NO_MORE_ITEMS
                    throw new InvalidDataException("Expected exactly one MSI property record.");
                return result;
            }
            finally { MsiCloseHandle(view); }
        }

        private static void RequireSuccess(uint status)
        {
            if (status != 0)
                throw new InvalidDataException("Read-only MSI property inspection failed (Windows Installer status " + status + ").");
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint MsiOpenDatabaseW(string path, IntPtr persist, out uint database);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int MsiQueryProductStateW(string productCode);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint MsiDatabaseOpenViewW(uint database, string query, out uint view);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiViewExecute(uint view, uint record);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiViewFetch(uint view, out uint record);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint MsiRecordGetStringW(uint record, uint field, StringBuilder value, ref uint length);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiCloseHandle(uint handle);
    }
}
