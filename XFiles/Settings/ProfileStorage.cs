using System;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.System.Profile;

namespace XFiles.Settings
{
    internal static class ProfileStorage
    {
        private const string ExternalFolder = @"E:\x-files";
        private static readonly Lazy<Task> Startup = new Lazy<Task>(InitializeCoreAsync);
        private static string _portableRoot;

        internal static string LocalRoot => ApplicationData.Current.LocalFolder.Path;
        internal static string ProfileRoot => _portableRoot ?? LocalRoot;
        internal static string PortableRoot => _portableRoot;

        internal static Task InitializeAsync() => Startup.Value;

        private static async Task InitializeCoreAsync()
        {
            string local = LocalRoot;
            bool xbox = AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Xbox";
            var result = await Task.Run(() =>
            {
                string path = PortableProfile.SelectRoot(local, xbox ? ExternalFolder : null, out var error);
                return (Path: path, Error: error);
            });
            _portableRoot = result.Path == local ? null : result.Path;

            Log.Init();
            if (result.Error != null)
                Log.Warn("ProfileStorage: could not use {Path}; using LocalState for this session", result.Error, ExternalFolder);
            Log.Info("ProfileStorage: active data profile is {Path}", ProfileRoot);
        }
    }
}
