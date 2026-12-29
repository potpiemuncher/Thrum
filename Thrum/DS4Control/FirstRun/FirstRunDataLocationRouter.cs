using System;
using System.IO;

namespace DS4Windows
{
    public enum FirstRunDataLocation
    {
        AppData,
        Portable,
    }

    internal interface IFirstRunDataLocationOperations
    {
        string AppDataPath { get; }
        string ExeDirectoryPath { get; }
        bool AdminNeeded();
        void SaveWhere(string path);
        void SaveDefault(string profilesXmlPath);
        bool DirectoryExists(string path);
        bool FileExists(string path);
        void DeleteDirectory(string path, bool recursive);
        void DeleteFile(string path);
        void ShowCannotDeleteOldSettings();
    }

    internal sealed class GlobalFirstRunDataLocationOperations :
        IFirstRunDataLocationOperations
    {
        public string AppDataPath => Global.appDataPpath;
        public string ExeDirectoryPath => Global.exedirpath;

        public bool AdminNeeded() => Global.AdminNeeded();
        public void SaveWhere(string path) => Global.SaveWhere(path);
        public void SaveDefault(string path) => Global.SaveDefault(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
        public bool FileExists(string path) => File.Exists(path);
        public void DeleteDirectory(string path, bool recursive) =>
            Directory.Delete(path, recursive);
        public void DeleteFile(string path) => File.Delete(path);

        public void ShowCannotDeleteOldSettings() =>
            System.Windows.MessageBox.Show(
                "Some old settings could not be deleted. Close other programs that may be using them, " +
                $"then delete Profiles.xml, Auto Profiles.xml and the Profiles folder in {ExeDirectoryPath} yourself.",
                ProductInfo.ProductName);
    }

    /// <summary>
    /// Routes the wizard's choice through the same Global calls, ordering and
    /// cleanup rules as SaveWhere. File operations are abstracted only so the
    /// routing can be pinned without touching a real configuration folder.
    /// </summary>
    internal sealed class FirstRunDataLocationRouter
    {
        private readonly IFirstRunDataLocationOperations operations;

        public FirstRunDataLocationRouter(
            IFirstRunDataLocationOperations operations)
        {
            this.operations = operations ??
                throw new ArgumentNullException(nameof(operations));
        }

        public bool PortableAllowed => !operations.AdminNeeded();

        public bool Apply(FirstRunDataLocation location, bool multipleSaveSpots,
            bool keepExistingSettings)
        {
            if (location == FirstRunDataLocation.Portable)
            {
                if (!PortableAllowed)
                {
                    return false;
                }

                ApplyPortable(multipleSaveSpots, keepExistingSettings);
                return true;
            }

            ApplyAppData(multipleSaveSpots, keepExistingSettings);
            return true;
        }

        private void ApplyPortable(bool multipleSaveSpots,
            bool keepExistingSettings)
        {
            operations.SaveWhere(operations.ExeDirectoryPath);
            if (multipleSaveSpots && !keepExistingSettings)
            {
                try
                {
                    if (operations.DirectoryExists(operations.AppDataPath))
                    {
                        operations.DeleteDirectory(operations.AppDataPath,
                            recursive: true);
                    }
                }
                catch
                {
                    // SaveWhere deliberately tolerates cleanup failures here.
                }
            }
            else if (!multipleSaveSpots)
            {
                SaveDefaultIfMissing(Path.Combine(
                    operations.ExeDirectoryPath, "Profiles.xml"));
            }
        }

        private void ApplyAppData(bool multipleSaveSpots,
            bool keepExistingSettings)
        {
            if (multipleSaveSpots && !keepExistingSettings)
            {
                // Each on its own: a missing Profiles folder used to throw out of
                // the wizard before Auto Profiles.xml was deleted, so the next
                // start asked again and failed again.
                bool clean = TryDelete(() => operations.DeleteDirectory(Path.Combine(
                    operations.ExeDirectoryPath, "Profiles"), recursive: true));
                clean &= TryDelete(() => operations.DeleteFile(Path.Combine(
                    operations.ExeDirectoryPath, "Profiles.xml")));
                clean &= TryDelete(() => operations.DeleteFile(Path.Combine(
                    operations.ExeDirectoryPath, "Auto Profiles.xml")));
                if (!clean)
                {
                    operations.ShowCannotDeleteOldSettings();
                }
            }
            else if (!multipleSaveSpots)
            {
                SaveDefaultIfMissing(Path.Combine(
                    operations.AppDataPath, "Profiles.xml"));
            }

            operations.SaveWhere(operations.AppDataPath);
        }

        private static bool TryDelete(Action delete)
        {
            try
            {
                delete();
                return true;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException ||
                ex is FileNotFoundException)
            {
                return true;
            }
            catch (Exception ex) when (ex is IOException ||
                ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        // First run is inferred from Auto Profiles.xml, so the wizard also
        // runs when only that file was removed. SaveDefault writes an empty
        // settings stub; over an existing Profiles.xml it erased the user's
        // settings.
        private void SaveDefaultIfMissing(string profilesXmlPath)
        {
            if (!operations.FileExists(profilesXmlPath))
            {
                operations.SaveDefault(profilesXmlPath);
            }
        }
    }
}
