using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Bommenkop;

[SupportedOSPlatform("windows")]
public static class LauncherPackage
{
    public static void Verify(string path, string version)
    {
        LauncherUpdates.ParseVersion(version);
        Check(MsiOpenDatabase(path, IntPtr.Zero, out uint database));
        try
        {
            if (Read(database, "ProductName") != "Bommenkop Player"
                || Read(database, "ProductVersion") != version
                || !Read(database, "UpgradeCode").Equals("{35CD5310-22F4-46F2-A2EB-5EE63B3A02D3}", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("This installer does not match the Bommenkop Player update.");
        }
        finally { MsiCloseHandle(database); }
    }

    private static string Read(uint database, string property)
    {
        Check(MsiDatabaseOpenView(database, $"SELECT `Value` FROM `Property` WHERE `Property` = '{property}'", out uint view));
        try
        {
            Check(MsiViewExecute(view, 0));
            Check(MsiViewFetch(view, out uint record));
            try
            {
                var value = new StringBuilder(512);
                uint size = 511;
                Check(MsiRecordGetString(record, 1, value, ref size));
                return value.ToString();
            }
            finally { MsiCloseHandle(record); }
        }
        finally { MsiCloseHandle(view); }
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new IOException("The launcher setup could not be inspected.", new Win32Exception((int)result));
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, EntryPoint = "MsiOpenDatabaseW")]
    private static extern uint MsiOpenDatabase(string path, IntPtr persistence, out uint database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, EntryPoint = "MsiDatabaseOpenViewW")]
    private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, EntryPoint = "MsiRecordGetStringW")]
    private static extern uint MsiRecordGetString(uint record, uint field, StringBuilder value, ref uint length);
    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(uint handle);
}
