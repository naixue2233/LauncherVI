using System;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    internal void SelectAccountCategory() => SelectCategory(Array.IndexOf(_categories, AccountButton));
    internal void SelectRepositoryCategory() => SelectCategory(Array.IndexOf(_categories, RepositoryButton));
    internal void SelectPersonalizationCategory() => SelectCategory(Array.IndexOf(_categories, PersonalizationButton));
    internal void SelectPluginsCategory() => SelectCategory(Array.IndexOf(_categories, PluginsButton));
    internal void SelectGameDirectoryCategory()
    {
        int index = Array.IndexOf(_categories, GameDirectoryButton);
        SelectCategory(index);
        OpenCategoryPage(index);
    }
}
