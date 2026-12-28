using Wayu;
internal static class HostMaintenance
{
    internal static Task<bool> Uninstall()=>AudioHostStartup.StopAndRemove();
}