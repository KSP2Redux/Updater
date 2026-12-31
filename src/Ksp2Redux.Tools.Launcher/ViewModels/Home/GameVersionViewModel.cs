using System.Text;
using Ksp2Redux.Tools.Launcher.Controls;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Launcher.ViewModels.Home;

public class GameVersionViewModel(GameVersion gameVersion, bool showChannel = true) : ViewModelBase, IGroupedComboBoxItem
{
    public string Channel = gameVersion.Channel;
    public string VersionString => !string.IsNullOrWhiteSpace(gameVersion.Label)
        ? gameVersion.Label
        : new StringBuilder()
            .Append('v')
            .Append(gameVersion.VersionNumber)
            .Append('.')
            .Append(gameVersion.BuildNumber)
            .Append(!showChannel || gameVersion.Channel == ReleaseChannels.STABLE
                ? string.Empty
                : new StringBuilder()
                    .Append('-')
                    .Append(ReleaseChannels.DisplayName(gameVersion.Channel).ToLower()).ToString())
            .ToString();

    public string ReleaseDateString => gameVersion.ReleasedAt is { } dateTime
        ? dateTime.ToLocalTime().ToString("yyyy-MM-dd")
        : string.Empty;

    public bool HasReleaseDate => gameVersion.ReleasedAt is not null;

    public bool IsSelectable => true;

    public GameVersion Version => gameVersion;

    public bool Equals(GameVersion? other)
    {
        return gameVersion.Equals(other);
    }
}
