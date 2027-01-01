using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Data.Json;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Hosting;
using Windows.UI.Composition;
using System.Numerics;
using Windows.System;
using Windows.System.Display;
using XFiles.Audio;
using XFiles.FileSystem;
using XFiles.Metadata;
using XFiles.Navigation;
using XFiles.Network;
using XFiles.Services;
using XFiles.Visualizers;


namespace XFiles.Controls
{
    public sealed partial class MillerColumnsPage
    {
        private int _previewUiGen;
        private bool _previewPanelsHidden;

        private async Task UpdatePreviewColumnAsync()
        {
            if (MediaPreview.IsAudioMode && MediaPreview.IsPlayerActive)
                return;

            int uiGen = ++_previewUiGen;
            HideAllPreviewPanels();
            _previewPanelsHidden = false;

            // If the incoming preview is NOT audio/video media, the inline player
            // must stop — otherwise the AudioGraph keeps playing with no UI to stop it
            // (music continues in the "background" after navigating to a folder/file).
            bool isMediaPreview = _navigator.Preview != null && _navigator.Preview.IsFilePreview &&
                (_navigator.Preview.PreviewType == FilePreviewType.Audio ||
                 _navigator.Preview.PreviewType == FilePreviewType.Video);

            if (!isMediaPreview && MediaPreview.IsPlayerActive)
            {
                Log.Info("UpdatePreviewColumn: non-media preview — stopping inline player");
                _mediaLoadTimer.Stop();
                _pendingMediaPath = null;
                MediaPreview.StopPlayer();
                _isMediaPlayerActive = false;
                UpdateMediaPlayerFocusUI();
                UpdateDisplayRequest();
                UpdateBgmDucking();
            }

            // At root: QuickRefPanel is visible, skip preview update
            if (_navigator.Parent == null)
            {
                PreviewHeader.Text = "";
                PreviewStatus.Text = "";
                return;
            }

            // Favorites column (root level): show the how-to guide instead of a
            // folder preview. After drilling into an actual favorite, IsFavorite is
            // false and the normal preview takes over.
            if (_navigator.Current?.IsFavorite == true)
            {
                ShowFavoritesGuide();
                return;
            }

            // Network locations column (no location context yet): show the how-to
            // guide for Add location / Download from URL. Shares and remote tree
            // columns (NetworkLocationId > 0) fall through to the live listing.
            if (_navigator.Current?.IsNetwork == true && _navigator.Current.NetworkLocationId == 0)
            {
                await ShowNetworkGuideAsync();
                return;
            }

            if (_navigator.Preview == null)
            {
                PreviewHeader.Text = "";
                PreviewStatus.Text = "";
                Log.Verb("UpdatePreviewColumn: preview is null");
                return;
            }

            Log.Verb("UpdatePreviewColumn: label={Label}, isFile={IsFile}, type={Type}",
                _navigator.Preview.Label, _navigator.Preview.IsFilePreview, _navigator.Preview.PreviewType);

            PreviewHeader.Text = _navigator.Preview.Label ?? "";

            if (!_navigator.Preview.IsFilePreview)
            {
                BindList(PreviewList, _navigator.Preview);
                PreviewStatus.Text = Formatting.FormatCount(_navigator.Preview.Entries);
                PreviewList.Visibility = Visibility.Visible;
            }
            else
            {
                switch (_navigator.Preview.PreviewType)
                {
                    case FilePreviewType.Text:
                        PreviewStatus.Text = _navigator.Preview.PreviewIsTruncated
                            ? $"{_navigator.Preview.PreviewFileType} (truncated)"
                            : _navigator.Preview.PreviewFileType;

                        string ext = Path.GetExtension(_navigator.Preview.Label ?? "");
                        bool isPlainText = PlainTextExtensions.Contains(ext);
                        Log.Dbg("UpdatePreviewColumn: ext={Ext} isPlainText={IsPlainText} contentLen={Len}",
                            ext, isPlainText, _navigator.Preview.PreviewTextContent?.Length ?? 0);

                        if (isPlainText)
                        {
                            PreviewTextBlock.Text = _navigator.Preview.PreviewTextContent ?? "";
                            PreviewTextScroll.Visibility = Visibility.Visible;
                            UiTransitions.PreviewReveal(PreviewTextScroll);
                        }
                        else if (FilePreviewService.IsSvgFile(ext))
                        {
                            string svgHtml = HighlightRenderer.BuildSvgHtml(
                                _navigator.Preview.PreviewTextContent ?? "");
                            _ = LoadHighlightHtml(svgHtml);
                            PreviewCodeView.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            string html = await BuildHighlightHtmlAsync(
                                _navigator.Preview.PreviewTextContent ?? "", ext);
                            if (uiGen != _previewUiGen) return;
                            _ = LoadHighlightHtml(html);
                            PreviewCodeView.Visibility = Visibility.Visible;
                        }
                        break;

                    case FilePreviewType.Image:
                        PreviewImage.Source = _navigator.Preview.PreviewImageSource;
                        int pw = _navigator.Preview.PreviewPixelWidth;
                        int ph = _navigator.Preview.PreviewPixelHeight;
                        int smallThreshold = 256;
                        int maxScale = 4;
                        if (pw > 0 && ph > 0 && (pw < smallThreshold || ph < smallThreshold))
                        {
                            PreviewImage.MaxWidth = Math.Min(pw * maxScale, 1024);
                            PreviewImage.MaxHeight = Math.Min(ph * maxScale, 1024);
                        }
                        else
                        {
                            PreviewImage.MaxWidth = double.PositiveInfinity;
                            PreviewImage.MaxHeight = double.PositiveInfinity;
                        }
                        PreviewStatus.Text = _navigator.Preview.PreviewFileType;
                        PreviewImagePanel.Visibility = Visibility.Visible;
                        UiTransitions.PreviewReveal(PreviewImagePanel);
                        break;

                    case FilePreviewType.Pdf:
                        PreviewImage.Source = _navigator.Preview.PreviewImageSource;
                        int pdfPw = _navigator.Preview.PreviewPixelWidth;
                        int pdfPh = _navigator.Preview.PreviewPixelHeight;
                        if (pdfPw > 0 && pdfPh > 0)
                        {
                            PreviewImage.MaxWidth = double.PositiveInfinity;
                            PreviewImage.MaxHeight = double.PositiveInfinity;
                        }
                        int pageCount = _navigator.Preview.PreviewPdfPageCount;
                        PreviewStatus.Text = pageCount > 1
                            ? $"{_navigator.Preview.PreviewFileType} — 1/{pageCount} pages"
                            : _navigator.Preview.PreviewFileType;
                        PreviewImagePanel.Visibility = Visibility.Visible;
                        UiTransitions.PreviewReveal(PreviewImagePanel);
                        break;

                    case FilePreviewType.Audio:
                        string audioPath = _navigator.Preview.PreviewFilePath;
                        Log.Dbg("UpdatePreviewColumn: media type={Type} path={Path}", _navigator.Preview.PreviewType, audioPath);

                        if (IsRemoteMediaPreview)
                        {
                            // Remote SMB chiptune: cache fully, then the local
                            // chiptune path (the streaming pipeline can't decode
                            // .spc/.gbs/.vgz/.usf/.psf — it would play silence).
                            if (RetroAudioPlayer.IsChiptuneFile(Path.GetExtension(_navigator.Preview.Label ?? "")))
                            {
                                string tempPath = await CacheRemoteFileAsync(
                                    _navigator.Preview.NetworkLocationId,
                                    _navigator.Preview.NetworkShareName,
                                    _navigator.Preview.NetworkPath,
                                    _navigator.Preview.Label ?? "track");
                                if (uiGen != _previewUiGen) return;
                                if (tempPath == null)
                                {
                                    _ = AlertDialogControl.ShowAsync("Failed to download the chiptune file.", AlertType.Error);
                                    break;
                                }
                                PreviewStatus.Text = _navigator.Preview.PreviewFileType;
                                PreviewMediaPanel.Visibility = Visibility.Visible;
                                MediaPreview.Stop();
                                MediaPreview.LoadChiptuneTrack(tempPath, 0);
                                MediaPreview.SetNetworkContext(
                                    _navigator.Preview.NetworkShareName, _navigator.Preview.NetworkPath);
                                break;
                            }

                            // Remote SMB audio: stream inline into the AudioGraph player.
                            PreviewStatus.Text = _navigator.Preview.PreviewFileType;
                            PreviewMediaPanel.Visibility = Visibility.Visible;
                            _inFlightRemoteTask = PlayRemoteAudioInlineAsync();
                            await _inFlightRemoteTask;
                            break;
                        }

                        if (_navigator.Preview.PreviewChiptuneTrack >= 0)
                        {
                            // Chiptune subsong selected from a drilled-in track list:
                            // decode that specific track from the source.
                            PreviewStatus.Text = _navigator.Preview.PreviewFileType;
                            PreviewMediaPanel.Visibility = Visibility.Visible;
                            MediaPreview.LoadChiptuneTrack(
                                _navigator.Preview.PreviewChiptuneSource,
                                _navigator.Preview.PreviewChiptuneTrack);
                            break;
                        }

                        PreviewStatus.Text = _navigator.Preview.PreviewFileType;
                        PreviewMediaPanel.Visibility = Visibility.Visible;
                        _previewNetworkPath = null;
                        MediaPreview.ShowPlaceholder(audioPath);
                        _pendingMediaPath = audioPath;
                        _mediaLoadTimer.Stop();
                        _mediaLoadTimer.Start();
                        break;

                    case FilePreviewType.Video:
                        string videoPath = _navigator.Preview.PreviewFilePath;
                        Log.Dbg("UpdatePreviewColumn: media type={Type} path={Path}", _navigator.Preview.PreviewType, videoPath);

                        if (IsRemoteMediaPreview)
                        {
                            if (IsFtpProtocol(_navigator.Preview.NetworkProtocol))
                            {
                                // FTP video: show as unsupported format with explanation.
                                MediaPreview.Stop();

                                string proto = _navigator.Preview.NetworkProtocol.ToString().ToLowerInvariant();
                                PreviewUnsupportedIcon.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(
                                    new Uri($"ms-appx:///Assets/Views/MainPage/mainpage-network-{proto}-128.png"));
                                PreviewUnsupportedFileName.Text = _navigator.Preview.Label ?? System.IO.Path.GetFileName(videoPath);
                                PreviewUnsupportedType.Text = _navigator.Preview.PreviewFileType ?? "";
                                PreviewUnsupportedSize.Text = Formatting.FormatSize(_navigator.Preview.PreviewFileSize);
                                PreviewUnsupportedComment.Text =
                                    "FTP/FTPS video playback is not supported.";
                                PreviewUnsupportedComment.Visibility = Visibility.Visible;
                                PreviewUnsupportedHintIcon.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(
                                    new Uri("ms-appx:///Assets/GamepadButtons/abxy/y.png"));
                                PreviewUnsupportedHintText.Text = "Copy to local folder to watch";
                                PreviewUnsupportedHint.Visibility = Visibility.Visible;
                                PreviewStatus.Text = "";
                                PreviewUnsupportedPanel.Visibility = Visibility.Visible;
                                break;
                            }
                            // Remote SMB/SFTP video: stream inline into the pane's player.
                            PreviewStatus.Text = _navigator.Preview.PreviewFileType;
                            PreviewMediaPanel.Visibility = Visibility.Visible;
                            _inFlightRemoteTask = PlayRemoteVideoInlineAsync();
                            await _inFlightRemoteTask;
                            break;
                        }

                        PreviewStatus.Text = _navigator.Preview.PreviewFileType;
                        PreviewMediaPanel.Visibility = Visibility.Visible;
                        _previewNetworkPath = null;
                        MediaPreview.ShowVideoPlaceholder();
                        _pendingMediaPath = videoPath;
                        _mediaLoadTimer.Stop();
                        _mediaLoadTimer.Start();
                        break;

                    case FilePreviewType.Rom:
                        string romName = _navigator.Preview.PreviewTextContent ?? "";
                        string romSystem = _navigator.Preview.PreviewRomSystem ?? "ROM";
                        string romFileType = _navigator.Preview.PreviewFileType ?? "";
                        string romIcon = _navigator.Preview.PreviewRomIconPath ?? "";

                        RomTitleText.Text = romName;

                        // System icon
                        if (!string.IsNullOrEmpty(romIcon))
                        {
                            var romUri = new Uri(romIcon);
                            if (!(RomSystemIcon.Source is Windows.UI.Xaml.Media.Imaging.BitmapImage existingRom) ||
                                existingRom.UriSource != romUri)
                            {
                                RomSystemIcon.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(romUri);
                            }
                        }

                        // Reset cover art and gamelist UI state
                        RomCoverImage.Visibility = Visibility.Collapsed;
                        RomMetaLine2.Visibility = Visibility.Collapsed;
                        RomMetaLine3.Visibility = Visibility.Collapsed;
                        RomDescriptionText.Visibility = Visibility.Collapsed;
                        RomDescSeparator.Visibility = Visibility.Collapsed;

                        // Gamelist enrichment
                        bool hasGamelist = _navigator.Preview.PreviewHasGamelistData;
                        if (hasGamelist)
                        {
                            string genre = _navigator.Preview.PreviewRomGenre ?? "";
                            int players = _navigator.Preview.PreviewRomPlayers;
                            string metaLine1 = romSystem;
                            if (!string.IsNullOrEmpty(genre))
                                metaLine1 += $" — {genre}";
                            if (players > 0)
                                metaLine1 += $", {players} player{(players == 1 ? "" : "s")}";
                            RomMetaLine1.Text = metaLine1;

                            string dev = _navigator.Preview.PreviewRomDeveloper ?? "";
                            string pub = _navigator.Preview.PreviewRomPublisher ?? "";
                            if (!string.IsNullOrEmpty(dev) || !string.IsNullOrEmpty(pub))
                            {
                                string devPub = "";
                                if (!string.IsNullOrEmpty(dev)) devPub = dev;
                                if (!string.IsNullOrEmpty(pub))
                                {
                                    if (devPub.Length > 0) devPub += " · ";
                                    devPub += pub;
                                }
                                RomMetaLine2.Text = devPub;
                                RomMetaLine2.Visibility = Visibility.Visible;
                            }

                            float rating = _navigator.Preview.PreviewRomRating;
                            int year = _navigator.Preview.PreviewRomReleaseYear;
                            if (rating > 0 || year > 0)
                            {
                                string ratingYear = "";
                                if (rating > 0)
                                {
                                    int stars = (int)Math.Round(rating * 5);
                                    ratingYear = new string('★', Math.Min(stars, 5)) +
                                                 new string('☆', Math.Max(5 - stars, 0));
                                }
                                if (year > 0)
                                {
                                    if (ratingYear.Length > 0) ratingYear += "  ";
                                    ratingYear += year.ToString();
                                }
                                RomMetaLine3.Text = ratingYear;
                                RomMetaLine3.Visibility = Visibility.Visible;
                            }

                            string desc = _navigator.Preview.PreviewRomDescription ?? "";
                            if (!string.IsNullOrEmpty(desc))
                            {
                                RomDescriptionText.Text = desc;
                                RomDescriptionText.Visibility = Visibility.Visible;
                                RomDescSeparator.Visibility = Visibility.Visible;
                            }
                        }
                        else
                        {
                            // No gamelist: simple "System ROM" line
                            RomMetaLine1.Text = $"{romSystem} ROM";
                        }

                        RomSizeText.Text = Formatting.FormatSize(_navigator.Preview.PreviewFileSize);
                        PreviewRomPanel.Visibility = Visibility.Visible;
                        UiTransitions.PreviewReveal(PreviewRomPanel);
                        PreviewStatus.Text = hasGamelist
                            ? $"{romSystem} — {romFileType}"
                            : $"{romSystem} — {romFileType}";

                        // Cover art: gamelist local → LibRetro → system icon (stays)
                        string localCover = _navigator.Preview.PreviewRomCoverLocalPath;
                        if (!string.IsNullOrEmpty(localCover) && DirectoryScanner.FileExists(localCover))
                        {
                            _ = LoadRomCoverFromLocalFileAsync(localCover);
                        }
                        else
                        {
                            // No local cover: try LibRetro fetch
                            _ = FetchRomCoverArtAsync(romSystem, romName);
                        }
                        break;

                    case FilePreviewType.Error:
                        {
                            string msg = _navigator.Preview.PreviewErrorMessage ?? "Unknown error";
                            bool devOnly = msg.IndexOf("only allowed for developer packages", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (devOnly)
                            {
                                PreviewErrorIcon.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(
                                    new Uri("ms-appx:///Assets/Views/MillerColumnsPage/millercolumnspage-access-denied-100.png"));
                                PreviewErrorTitle.Text = "Developer-only app";
                                PreviewErrorText.Text = "X-Files can open the files of developer (homebrew) apps, but not store apps like this one. Try a different app.";
                            }
                            else
                            {
                                PreviewErrorIcon.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(
                                    new Uri("ms-appx:///Assets/Views/MillerColumnsPage/millercolumnspage-error-100.png"));
                                PreviewErrorTitle.Text = "Can't access this entry";
                                PreviewErrorText.Text = msg;
                            }
                            PreviewStatus.Text = "";
                            PreviewErrorPanel.Visibility = Visibility.Visible;
                            break;
                        }

                    case FilePreviewType.Unsupported:
                        {
                            string previewPath = _navigator.Preview.PreviewFilePath ?? "";
                            bool isInsideArchive = previewPath.Contains("|");
                            string fileExt = System.IO.Path.GetExtension(previewPath);
                            bool isMedia = FilePreviewService.IsAudioFile(fileExt) || FilePreviewService.IsVideoFile(fileExt)
                                || FilePreviewService.IsChiptuneFile(fileExt);

                            if (isInsideArchive && isMedia)
                            {
                                PreviewArchiveMediaPanel.Visibility = Visibility.Visible;
                            }
                            else
                            {
                                string iconFile = EntryViewModel.GetLargeFileIcon(previewPath);
                                PreviewUnsupportedIcon.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(
                                    new Uri($"ms-appx:///Assets/FileTypes/{iconFile}"));

                                string fileName = _navigator.Preview.Label ?? Path.GetFileName(previewPath);
                                PreviewUnsupportedFileName.Text = string.IsNullOrEmpty(fileName) ? "No Preview" : fileName;
                                PreviewUnsupportedType.Text = _navigator.Preview.PreviewFileType ?? "";
                                PreviewUnsupportedSize.Text = Formatting.FormatSize(_navigator.Preview.PreviewFileSize);
                                PreviewStatus.Text = "";

                                bool isPressACard = false;
                                if (!string.IsNullOrEmpty(_navigator.Preview.PreviewTextContent))
                                {
                                    // Network archive deferral card — "Press A to browse
                                    // archive contents." Render it with the actual A-button
                                    // asset (matching the Y-button hint pattern) instead of
                                    // plain text.
                                    if (_navigator.Preview.PreviewTextContent.StartsWith("Press A", StringComparison.OrdinalIgnoreCase))
                                    {
                                        PreviewUnsupportedHintIcon.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(
                                            new Uri("ms-appx:///Assets/GamepadButtons/abxy/a.png"));
                                        PreviewUnsupportedHintText.Text =
                                            _navigator.Preview.PreviewTextContent.Replace("Press A to ", "").Trim();
                                        PreviewUnsupportedHint.Visibility = Visibility.Visible;
                                        PreviewUnsupportedComment.Text = "";
                                        PreviewUnsupportedComment.Visibility = Visibility.Collapsed;
                                        isPressACard = true;
                                    }
                                    else
                                    {
                                        // Custom action hint.
                                        PreviewUnsupportedComment.Text = _navigator.Preview.PreviewTextContent;
                                        PreviewUnsupportedComment.Visibility = Visibility.Visible;
                                    }
                                }
                                else
                                {
                                    PreviewUnsupportedComment.Text = "";
                                    PreviewUnsupportedComment.Visibility = Visibility.Collapsed;
                                }

                                // Collapse the video-only hint ("Copy to local folder to watch")
                                // unless we just showed the A-button deferral card.
                                if (!isPressACard)
                                    PreviewUnsupportedHint.Visibility = Visibility.Collapsed;

                                PreviewUnsupportedPanel.Visibility = Visibility.Visible;
                            }
                        }
                        break;

                    default:
                        PreviewStatus.Text = _navigator.Preview.PreviewFileType ?? "";
                        break;
                }
            }
        }

        private string _inFlightRemoteShare;
        private string _inFlightRemotePath;
        private Task _inFlightRemoteTask;
        private bool _pendingRemoteAutoPlay;

        private bool IsInFlightRemoteMedia(string share, string path) =>
            !string.IsNullOrEmpty(_inFlightRemotePath) &&
            string.Equals(_inFlightRemoteShare, share, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_inFlightRemotePath, path, StringComparison.OrdinalIgnoreCase);

        private bool IsRemoteMediaPreview =>
            _navigator?.Preview != null &&
            _navigator.Preview.IsNetwork &&
            !string.IsNullOrEmpty(_navigator.Preview.NetworkPath);

        private async Task PlayRemoteVideoInlineAsync()
        {
            int uiGen = _previewUiGen;
            var p = _navigator.Preview;
            if (p == null) return;
            _inFlightRemoteShare = p.NetworkShareName;
            _inFlightRemotePath = p.NetworkPath;
            _pendingRemoteAutoPlay = false;
            MediaPreview.ShowVideoPlaceholder();
            Stream stream = null;
            try
            {
                try
                {
                    stream = await _navigator.OpenNetworkStreamAsync(p.NetworkLocationId, p.NetworkShareName, p.NetworkPath);
                }
                catch (Exception ex)
                {
                    Log.Warn("PlayRemoteVideoInlineAsync: failed to open stream: {Error}", ex.Message);
                    if (uiGen == _previewUiGen) PreviewStatus.Text = "Stream unavailable — try again";
                    return;
                }
                if (stream == null) return;
                if (uiGen != _previewUiGen)
                {
                    try { stream.Dispose(); } catch { }
                    return;
                }
                _previewNetworkLocationId = p.NetworkLocationId;
                _previewNetworkShare = p.NetworkShareName;
                _previewNetworkPath = p.NetworkPath;
                Func<Stream> reopen = () => Task.Run(() =>
                    _navigator.OpenNetworkStreamAsync(p.NetworkLocationId, p.NetworkShareName, p.NetworkPath))
                    .GetAwaiter().GetResult();
                MediaPreview.LoadRemoteStream(
                    new RemoteStream(stream, reopen),
                    MimeForRemoteFile(Path.GetExtension(p.Label ?? "")),
                    p.NetworkShareName,
                    p.NetworkPath);
                if (_pendingRemoteAutoPlay)
                {
                    _pendingRemoteAutoPlay = false;
                    Log.Info("PlayRemoteVideoInlineAsync: honoring queued play request for '{Name}'", p.Label);
                    MediaPreview.TogglePlayPause();
                    UpdateMediaPlayerFocusUI();
                }
            }
            finally
            {
                if (uiGen == _previewUiGen)
                {
                    _inFlightRemoteShare = null;
                    _inFlightRemotePath = null;
                    _inFlightRemoteTask = null;
                }
            }
        }

        private async Task PlayRemoteAudioInlineAsync()
        {
            int uiGen = _previewUiGen;
            var p = _navigator.Preview;
            if (p == null) return;
            _inFlightRemoteShare = p.NetworkShareName;
            _inFlightRemotePath = p.NetworkPath;
            _pendingRemoteAutoPlay = false;
            Stream stream = null;
            try
            {
                try
                {
                    stream = await _navigator.OpenNetworkStreamAsync(p.NetworkLocationId, p.NetworkShareName, p.NetworkPath);
                }
                catch (Exception ex)
                {
                    Log.Warn("PlayRemoteAudioInlineAsync: failed to open stream: {Error}", ex.Message);
                    if (uiGen == _previewUiGen) PreviewStatus.Text = "Stream unavailable — try again";
                    return;
                }
                if (stream == null) return;
                if (uiGen != _previewUiGen)
                {
                    try { stream.Dispose(); } catch { }
                    return;
                }
                _previewNetworkLocationId = p.NetworkLocationId;
                _previewNetworkShare = p.NetworkShareName;
                _previewNetworkPath = p.NetworkPath;
                Func<Stream> reopen = () => Task.Run(() =>
                    _navigator.OpenNetworkStreamAsync(p.NetworkLocationId, p.NetworkShareName, p.NetworkPath))
                    .GetAwaiter().GetResult();
                await MediaPreview.LoadRemoteAudio(
                    new RemoteStream(stream, reopen),
                    MimeForRemoteFile(Path.GetExtension(p.Label ?? "")),
                    Path.GetFileNameWithoutExtension(p.Label ?? ""),
                    id3StreamFactory: reopen, networkShare: p.NetworkShareName, networkPath: p.NetworkPath);
                if (uiGen != _previewUiGen) return;
                if (_pendingRemoteAutoPlay)
                {
                    _pendingRemoteAutoPlay = false;
                    Log.Info("PlayRemoteAudioInlineAsync: honoring queued play request for '{Name}'", p.Label);
                    MediaPreview.TogglePlayPause();
                    UpdateMediaPlayerFocusUI();
                }
            }
            finally
            {
                if (uiGen == _previewUiGen)
                {
                    _inFlightRemoteShare = null;
                    _inFlightRemotePath = null;
                    _inFlightRemoteTask = null;
                }
            }
        }

        private void HideAllPreviewPanels(bool keepMedia = false)
        {
            _coverArtCts?.Cancel();
            if (_previewPanelsHidden) return;
            _previewPanelsHidden = true;

            PreviewList.Visibility = Visibility.Collapsed;
            PreviewTextScroll.Visibility = Visibility.Collapsed;
            PreviewCodeView.Visibility = Visibility.Collapsed;
            PreviewImagePanel.Visibility = Visibility.Collapsed;
            if (!keepMedia)
            {
                PreviewMediaPanel.Visibility = Visibility.Collapsed;
                _mediaLoadTimer.Stop();
                MediaPreview.Stop();
                _previewNetworkPath = null;
            }
            PreviewRomPanel.Visibility = Visibility.Collapsed;
            PreviewErrorPanel.Visibility = Visibility.Collapsed;
            PreviewUnsupportedPanel.Visibility = Visibility.Collapsed;
            PreviewUnsupportedComment.Visibility = Visibility.Collapsed;
            PreviewUnsupportedHint.Visibility = Visibility.Collapsed;
            PreviewArchiveMediaPanel.Visibility = Visibility.Collapsed;
            FavoritesGuidePanel.Visibility = Visibility.Collapsed;
            NetworkGuidePanel.Visibility = Visibility.Collapsed;
        }

        private void ShowFavoritesGuide()
        {
            HideAllPreviewPanels();
            _previewPanelsHidden = false;
            PreviewHeader.Text = "";
            PreviewStatus.Text = "";
            FavoritesGuidePanel.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Network root-column preview: a contextual guide that reacts to the
        /// selected row — general overview (..), a focused card for each action
        /// row, or a server details card for a saved location.
        /// </summary>
        private async Task ShowNetworkGuideAsync()
        {
            HideAllPreviewPanels();
            _previewPanelsHidden = false;
            PreviewHeader.Text = "";
            PreviewStatus.Text = "";
            NetworkGuidePanel.Visibility = Visibility.Visible;

            NetworkOverviewPanel.Visibility = Visibility.Collapsed;
            NetworkAddPanel.Visibility = Visibility.Collapsed;
            NetworkDownloadPanel.Visibility = Visibility.Collapsed;
            NetworkServerPanel.Visibility = Visibility.Collapsed;

            FileEntry selected = null;
            var current = _navigator.Current;
            if (current != null && current.SelectedIndex >= 0 && current.SelectedIndex < current.Entries.Count)
                selected = current.Entries[current.SelectedIndex];

            if (selected == null || selected.IsSeparator || selected.Name == "..")
            {
                NetworkOverviewPanel.Visibility = Visibility.Visible;
                return;
            }

            switch (selected.ActionKind)
            {
                case ActionKind.AddLocation:
                    NetworkAddPanel.Visibility = Visibility.Visible;
                    return;
                case ActionKind.DownloadUrl:
                    NetworkDownloadPanel.Visibility = Visibility.Visible;
                    return;
            }

            if (selected.IsNetwork && selected.NetworkLocationId > 0)
            {
                int uiGen = _previewUiGen;
                var config = await NetworkServerManager.GetAsync((int)selected.NetworkLocationId);
                if (uiGen != _previewUiGen) return;
                if (config != null)
                {
                    NetworkServerTitle.Text = NetworkUrl.DisplayName(config);
                    NetworkServerHost.Text = config.Host;
                    NetworkServerUser.Text = string.IsNullOrEmpty(config.Username) ? "(guest)" : config.Username;
                    NetworkServerShare.Text = string.IsNullOrEmpty(config.Share) ? "(all shares)" : config.Share;
                    NetworkServerProtocol.Text = ProtocolLabel(config.Protocol);
                    NetworkServerIcon.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(
                        new Uri($"ms-appx:///Assets/Views/MainPage/mainpage-network-{config.Protocol.ToString().ToLowerInvariant()}-128.png"));
                    int port = config.Port > 0 ? config.Port : NetworkUrl.DefaultPort(config.Protocol);
                    if (port > 0 && port != NetworkUrl.DefaultPort(config.Protocol))
                    {
                        NetworkServerPortRow.Visibility = Visibility.Visible;
                        NetworkServerPort.Text = port.ToString();
                    }
                    else
                    {
                        NetworkServerPortRow.Visibility = Visibility.Collapsed;
                    }
                    NetworkServerPanel.Visibility = Visibility.Visible;
                    return;
                }
            }

            NetworkOverviewPanel.Visibility = Visibility.Visible;
        }

        private static string ProtocolLabel(NetworkProtocol protocol)
        {
            switch (protocol)
            {
                case NetworkProtocol.Smb: return "SMB (Windows Share)";
                case NetworkProtocol.Ftp: return "FTP";
                case NetworkProtocol.Ftps: return "FTPS";
                case NetworkProtocol.Sftp: return "SFTP";
                case NetworkProtocol.Webdav: return "WebDAV";
                default: return protocol.ToString();
            }
        }

        private async Task<string> BuildHighlightHtmlAsync(string code, string extension)
        {
            string lang = HighlightRenderer.GetHighlightLang(extension);
            string escaped = HighlightRenderer.HtmlEncode(code);

            await EnsureHighlightAssetsLoadedAsync();

            Log.Dbg("BuildHighlightHtmlAsync: ext={Ext} lang={Lang} cssLen={CssLen} codeLen={CodeLen} jsLen={JsLen}",
                extension, lang, _highlightCss?.Length ?? 0, code?.Length ?? 0, _highlightJs?.Length ?? 0);

            return HighlightRenderer.BuildHighlightHtml(escaped, lang, _highlightCss, _highlightJs);
        }

        private async Task LoadHighlightHtml(string html)
        {
            try
            {
                Log.Dbg("LoadHighlightHtml: NavigateToString ({Len} chars)", html.Length);
                PreviewCodeView.NavigateToString(html);
            }
            catch (Exception ex)
            {
                Log.Err("Failed NavigateToString", ex);
            }
        }

        private static async Task EnsureHighlightAssetsLoadedAsync()
        {
            if (_highlightJs != null && _highlightCss != null) return;

            try
            {
                Log.Dbg("EnsureHighlightAssetsLoadedAsync: loading JS...");
                var jsFile = await StorageFile.GetFileFromApplicationUriAsync(
                    new Uri("ms-appx:///Assets/highlight.min.js"));
                _highlightJs = await FileIO.ReadTextAsync(jsFile);
                Log.Dbg("EnsureHighlightAssetsLoadedAsync: JS loaded, {Len} chars", _highlightJs.Length);

                Log.Dbg("EnsureHighlightAssetsLoadedAsync: loading CSS...");
                var cssFile = await StorageFile.GetFileFromApplicationUriAsync(
                    new Uri("ms-appx:///Assets/highlight-aco.css"));
                _highlightCss = await FileIO.ReadTextAsync(cssFile);
                Log.Dbg("EnsureHighlightAssetsLoadedAsync: CSS loaded, {Len} chars", _highlightCss.Length);
            }
            catch (Exception ex)
            {
                Log.Err("Failed to load highlight.js assets", ex);
                _highlightJs = "";
                _highlightCss = "";
            }
        }

        private void BindList(ListView listView, ColumnState state)
        {
            var vms = state.Entries.Select(e => new EntryViewModel
            {
                Name = e.Name,
                FullPath = e.FullPath,
                IsDirectory = e.IsDirectory,
                IsDrive = e.IsDrive,
                IsArchive = e.IsArchive,
                IsVirtual = e.IsVirtual,
                IsPortal = e.IsPortal,
                PortalKnownFolder = e.PortalKnownFolder,
                PortalPackageFullName = e.PortalPackageFullName,
                PortalPath = e.PortalPath,
                IsSeparator = e.IsSeparator,
                IsFavorite = e.FullPath != null && FileSystem.FavoritesManager.IsFavorite(e.FullPath),
                SizeBytes = e.SizeBytes,
                ArchiveRootPath = e.ArchiveRootPath,
                ArchiveInternalPath = e.ArchiveInternalPath,
                IsChiptune = e.IsChiptune,
                ChiptuneTrackIndex = e.ChiptuneTrackIndex,
                ChiptuneSourcePath = e.ChiptuneSourcePath,
                IsNetwork = e.IsNetwork,
                ActionKind = e.ActionKind,
                NetworkLocationId = e.NetworkLocationId,
                NetworkShareName = e.NetworkShareName,
                NetworkPath = e.NetworkPath,
                NetworkProtocol = e.NetworkProtocol,
                IsDotDot = (e.Name == "..")
            }).ToList();

            listView.ItemsSource = vms;
        }

        private void BindParentList(ListView listView, ColumnState state, string highlightName)
        {
            var vms = state.Entries.Select(e => new EntryViewModel
            {
                Name = e.Name,
                FullPath = e.FullPath,
                IsDirectory = e.IsDirectory,
                IsDrive = e.IsDrive,
                IsArchive = e.IsArchive,
                IsVirtual = e.IsVirtual,
                IsPortal = e.IsPortal,
                PortalKnownFolder = e.PortalKnownFolder,
                PortalPackageFullName = e.PortalPackageFullName,
                PortalPath = e.PortalPath,
                IsSeparator = e.IsSeparator,
                IsFavorite = e.FullPath != null && FileSystem.FavoritesManager.IsFavorite(e.FullPath),
                SizeBytes = e.SizeBytes,
                ArchiveRootPath = e.ArchiveRootPath,
                ArchiveInternalPath = e.ArchiveInternalPath,
                IsChiptune = e.IsChiptune,
                ChiptuneTrackIndex = e.ChiptuneTrackIndex,
                ChiptuneSourcePath = e.ChiptuneSourcePath,
                IsNetwork = e.IsNetwork,
                ActionKind = e.ActionKind,
                NetworkLocationId = e.NetworkLocationId,
                NetworkShareName = e.NetworkShareName,
                NetworkPath = e.NetworkPath,
                NetworkProtocol = e.NetworkProtocol,
                IsHighlighted = (highlightName != null && e.Name == highlightName),
                IsDotDot = (e.Name == "..")
            }).ToList();

            listView.ItemsSource = vms;

            if (highlightName != null)
            {
                int hlIdx = vms.FindIndex(v => v.IsHighlighted);
                if (hlIdx >= 0)
                {
                    _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                    {
                        if (listView.Items.Count > hlIdx)
                            listView.ScrollIntoView(listView.Items[hlIdx]);
                    });
                }
            }
        }

        private void BindCurrentList(ColumnState state)
        {
            var vms = state.Entries.Select(e => new EntryViewModel
            {
                Name = e.Name,
                FullPath = e.FullPath,
                IsDirectory = e.IsDirectory,
                IsDrive = e.IsDrive,
                IsArchive = e.IsArchive,
                IsVirtual = e.IsVirtual,
                IsPortal = e.IsPortal,
                PortalKnownFolder = e.PortalKnownFolder,
                PortalPackageFullName = e.PortalPackageFullName,
                PortalPath = e.PortalPath,
                IsSeparator = e.IsSeparator,
                IsFavorite = e.FullPath != null && FileSystem.FavoritesManager.IsFavorite(e.FullPath),
                SizeBytes = e.SizeBytes,
                ArchiveRootPath = e.ArchiveRootPath,
                ArchiveInternalPath = e.ArchiveInternalPath,
                IsChiptune = e.IsChiptune,
                ChiptuneTrackIndex = e.ChiptuneTrackIndex,
                ChiptuneSourcePath = e.ChiptuneSourcePath,
                IsNetwork = e.IsNetwork,
                ActionKind = e.ActionKind,
                NetworkLocationId = e.NetworkLocationId,
                NetworkShareName = e.NetworkShareName,
                NetworkPath = e.NetworkPath,
                NetworkProtocol = e.NetworkProtocol,
                IsDotDot = (e.Name == "..")
            }).ToList();

            CurrentList.ItemsSource = vms;

            Log.Dbg("BindCurrentList: state.SelectedIndex={StateIndex}, itemCount={Count}", state.SelectedIndex, vms.Count);
            if (state.SelectedIndex >= 0 && state.SelectedIndex < CurrentList.Items.Count)
                CurrentList.SelectedIndex = state.SelectedIndex;

            // ItemsSource was just set — containers aren't realized yet, so an immediate
            // ScrollIntoView is a no-op. Defer to low priority so the restored selection
            // becomes visible after layout (drill out / search / refresh).
            if (CurrentList.SelectedIndex >= 0)
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                {
                    if (CurrentList.SelectedIndex >= 0)
                        CurrentList.ScrollIntoView(CurrentList.Items[CurrentList.SelectedIndex]);
                });
            }

            CurrentList.Focus(FocusState.Programmatic);
        }

        private bool _columnCompositionInit;
        private Compositor _columnCompositor;
        private CubicBezierEasingFunction _columnEaseOut;

        private void EnsureColumnComposition()
        {
            if (_columnCompositionInit) return;
            _columnCompositionInit = true;

            ElementCompositionPreview.SetIsTranslationEnabled(ParentColumn, true);
            ElementCompositionPreview.SetIsTranslationEnabled(CurrentColumn, true);
            ElementCompositionPreview.SetIsTranslationEnabled(PreviewColumn, true);

            var gridVisual = ElementCompositionPreview.GetElementVisual(ColumnsGrid);
            _columnCompositor = gridVisual.Compositor;
            gridVisual.Clip = _columnCompositor.CreateInsetClip();

            // Snappy ease-out curve (fast launch, silky cushioned settle — matches Xbox/yazi feel)
            _columnEaseOut = _columnCompositor.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1.0f),
                new Vector2(0.30f, 1.0f));
        }

        /// <summary>
        /// GPU-accelerated Windows.UI.Composition Miller-column slide animation.
        /// Runs on the DWM Compositor thread at locked 60 FPS and starts on the exact
        /// commit frame when the newly bound ListView items paint (zero frames lost to layout).
        /// </summary>
        private void SlideColumns(bool fromRight)
        {
            try
            {
                EnsureColumnComposition();
                if (_columnCompositor == null) return;

                float dir = fromRight ? 1f : -1f;
                AnimateColumnVisual(ParentColumn, dir * 72f, 200, 0.55f, 140);
                AnimateColumnVisual(CurrentColumn, dir * 118f, 220, 0.40f, 150);
                AnimateColumnVisual(PreviewColumn, dir * 148f, 240, 0.25f, 175);
            }
            catch (Exception ex)
            {
                Log.Warn("SlideColumns: composition animation failed: {Error}", ex.Message);
            }
        }

        private void AnimateColumnVisual(UIElement element, float startX, int slideMs, float startOpacity, int fadeMs)
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);

            var slideAnim = _columnCompositor.CreateScalarKeyFrameAnimation();
            slideAnim.InsertKeyFrame(0.0f, startX);
            slideAnim.InsertKeyFrame(1.0f, 0.0f, _columnEaseOut);
            slideAnim.Duration = TimeSpan.FromMilliseconds(slideMs);
            visual.StartAnimation("Translation.X", slideAnim);

            if (!_isMediaPlayerActive)
            {
                var fadeAnim = _columnCompositor.CreateScalarKeyFrameAnimation();
                fadeAnim.InsertKeyFrame(0.0f, startOpacity);
                fadeAnim.InsertKeyFrame(1.0f, 1.0f, _columnEaseOut);
                fadeAnim.Duration = TimeSpan.FromMilliseconds(fadeMs);
                visual.StartAnimation("Opacity", fadeAnim);
            }
        }

        private void CurrentList_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            switch (e.Key)
            {
                case Windows.System.VirtualKey.GamepadLeftTrigger:
                case Windows.System.VirtualKey.GamepadRightTrigger:
                    e.Handled = true;
                    break;
            }
        }

#if INPUT_LATENCY_DEBUG
        private long _selectionFrameTick = -1;
        private long _lastRenderLagLogMs;
        private static bool _renderProbeHooked;
#endif

        private void CurrentList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var items = _navigator.Current?.Entries;
            string itemName = (items != null && CurrentList.SelectedIndex >= 0 && CurrentList.SelectedIndex < items.Count)
                ? items[CurrentList.SelectedIndex].Name : "(none)";
#if INPUT_LATENCY_DEBUG
            Log.Info("SELECTION: index={Index} item=\"{Item}\" count={Count} updating={Updating} isMediaActive={MediaActive} at +{T}ms",
                CurrentList.SelectedIndex, itemName, items?.Count ?? 0, _updating, _isMediaPlayerActive, Environment.TickCount);
#endif

            if (_updating) return;
            if (CurrentList.SelectedIndex >= 0 && _navigator.Current != null)
            {
                _navigator.Current.SelectedIndex = CurrentList.SelectedIndex;

                if (!_isMediaPlayerActive)
                {
                    var selected = CurrentList.SelectedItem as EntryViewModel;

                    // At root: keep debounce for HDD spin-up, but don't update visual elements
                    // (PreviewHeader/PreviewStatus would bleed through the semi-transparent QuickRefPanel).
                    // Favorites column root: show the how-to guide instead of stale "Loading..." text.
                    if (_navigator.Parent != null)
                    {
                        if (_navigator.Current.IsFavorite)
                        {
                            ShowFavoritesGuide();
                        }
                        else
                        {
                            // Instant loading feedback — clear stale preview immediately
                            HideAllPreviewPanels();
                            string headerName = selected?.Name ?? "";
                            if (PreviewHeader.Text != headerName) PreviewHeader.Text = headerName;
                            if (PreviewStatus.Text != "Loading...") PreviewStatus.Text = "Loading...";
                        }
                    }

                    // Debounce preview update — must stay cleanly above D-pad repeat (68ms)
                    // so rapid scrolling never fires wasted disk/network round-trips mid-scroll.
                    int debounceMs = _navigator.Current.IsPortal
                        ? PortalPreviewDebounceMs
                        : (_navigator.Current.IsNetwork ? NetworkPreviewDebounceMs : PreviewDebounceMs);
                    _previewDebounceTimer.Interval = TimeSpan.FromMilliseconds(debounceMs);
                    _previewDebounceTimer.Stop();
                    _previewDebounceTimer.Start();
                }
            }

            // Update footer count
            int totalCount = _navigator.Current?.Entries.Count ?? 0;
            int selectedIndex = CurrentList.SelectedIndex >= 0 ? CurrentList.SelectedIndex + 1 : 0;
            FooterItemCount.Text = totalCount > 0 ? $"{selectedIndex}/{totalCount}" : "";

            // Update A button label based on selected item type
            UpdateFooterALabelFromSelection();

            // Refresh checkbox colors on selection change
            if (_isBatchMode) UpdateBatchCheckboxes();

#if INPUT_LATENCY_DEBUG
            Log.Info("SELECTION-DONE: index={Index} at +{T}ms", CurrentList.SelectedIndex, Environment.TickCount);

            // Render-lag probe: measures the delta between the selection event and
            // the next composition frame. Distinguishes a slow frame pipeline from a
            // slow selection animation (frame arrives fast, highlight fades in slow).
            _selectionFrameTick = Environment.TickCount;
            if (!_renderProbeHooked)
            {
                _renderProbeHooked = true;
                CompositionTarget.Rendering += OnRenderFrameProbe;
            }
#endif
        }

#if INPUT_LATENCY_DEBUG
        private void OnRenderFrameProbe(object sender, object e)
        {
            if (_selectionFrameTick < 0) return;
            long now = Environment.TickCount;
            long lag = now - _selectionFrameTick;
            _selectionFrameTick = -1;
            if (lag > 120 && now - _lastRenderLagLogMs > 1000)
            {
                Log.Info("RENDER-LAG: selection→frame {Lag}ms", lag);
                _lastRenderLagLogMs = now;
            }
        }
#endif

        private void OnPreviewDebounceTick(object sender, object e)
        {
            _previewDebounceTimer.Stop();
            if (MediaPreview.IsPlayerActive) return;
            _ = _navigator.OnSelectionChangedAsync();
        }

        private void ClaimInlineAudioPreview(string title, string fileType)
        {
            _previewDebounceTimer.Stop();
            _mediaLoadTimer.Stop();
            _pendingMediaPath = null;
            ++_previewUiGen;
            PreviewLoading.Visibility = Visibility.Collapsed;
            _showingCacheProgress = false;
            HideAllPreviewPanels(keepMedia: true);
            _previewPanelsHidden = false;
            PreviewHeader.Text = title;
            PreviewStatus.Text = fileType;
            PreviewMediaPanel.Visibility = Visibility.Visible;
        }

        private static readonly Windows.UI.Xaml.Media.SolidColorBrush _checkBorderNormal = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x55, 0x93, 0xC4, 0x3C));
        private static readonly Windows.UI.Xaml.Media.SolidColorBrush _checkBorderSelected = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x1A, 0x1D, 0x23));
        private static readonly Windows.UI.Xaml.Media.SolidColorBrush _checkFillNormal = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x93, 0xC4, 0x3C));
        private static readonly Windows.UI.Xaml.Media.SolidColorBrush _checkFillSelected = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x1A, 0x1D, 0x23));

        private void OnCurrentListContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.ItemContainer is Windows.UI.Xaml.Controls.ListViewItem container)
            {
                var vm = args.Item as EntryViewModel;
                var check = FindBatchCheck(container);
                if (check != null)
                {
                    bool showCheck = _isBatchMode && vm != null && !vm.IsDotDot;
                    check.Visibility = showCheck ? Visibility.Visible : Visibility.Collapsed;
                    bool isSelected = container.IsSelected;
                    check.BorderBrush = isSelected ? _checkBorderSelected : _checkBorderNormal;
                    var fill = check.FindName("BatchCheckFill") as Windows.UI.Xaml.Controls.Border;
                    if (fill != null)
                    {
                        bool isChecked = showCheck && vm != null && vm.IsSelected;
                        fill.Visibility = isChecked ? Visibility.Visible : Visibility.Collapsed;
                        fill.Background = isSelected ? _checkFillSelected : _checkFillNormal;
                    }
                }
            }
        }

        private void UpdateFooterALabel(string label)
        {
            FooterALabel.Text = label;
        }

        private void SetFooterLabels(string aLabel, string xLabel)
        {
            if (FooterALabel.Text != aLabel) UpdateFooterALabel(aLabel);
            if (FooterXLabel.Text != xLabel) FooterXLabel.Text = xLabel;
        }

        private void UpdateFooterALabelFromSelection()
        {
            var selected = CurrentList.SelectedItem as EntryViewModel;
            if (selected == null || FileActionSheetControl.IsOpen)
            {
                SetFooterLabels("Enter", "Refresh");
                return;
            }
            if (selected.IsDirectory || selected.IsArchive)
            {
                SetFooterLabels("Open", "Refresh");
                return;
            }
            string ext = System.IO.Path.GetExtension(selected.Name);
            if (FilePreviewService.IsImageFile(ext) && !FilePreviewService.IsSvgFile(ext)
                || FilePreviewService.IsPdfFile(ext))
            {
                SetFooterLabels("Open", "Refresh");
                return;
            }
            if (FilePreviewService.IsMediaFile(ext))
            {
                SetFooterLabels("Play", "Fullscreen");
                return;
            }
            SetFooterLabels("Menu", "Refresh");
        }

        private void UpdateClipboardIndicator()
        {
            if (ClipboardState.HasItems)
            {
                var count = ClipboardState.Count;
                var item = count == 1 ? "1 item" : $"{count} items";
                FooterClipboardIndicator.Text = $"\U0001F4CB Copied: {item}";
                FooterClipboardIndicator.Visibility = Visibility.Visible;
            }
            else
            {
                FooterClipboardIndicator.Text = "";
                FooterClipboardIndicator.Visibility = Visibility.Collapsed;
            }
            UpdateFooterXLabel();
        }

        private void UpdateFooterXLabel()
        {
            FooterXLabel.Text = "Refresh";
        }

        // --- Input handling ---

        private void OnKeyDown(object sender, KeyRoutedEventArgs e)
        {
            // GamepadInputService handles all gamepad input via polling.
            // Mark gamepad navigation keys as handled to suppress XAML's
            // built-in XY focus navigation sound (the "click" on DPad/A).
            switch (e.Key)
            {
                case Windows.System.VirtualKey.GamepadDPadUp:
                case Windows.System.VirtualKey.GamepadDPadDown:
                case Windows.System.VirtualKey.GamepadDPadLeft:
                case Windows.System.VirtualKey.GamepadDPadRight:
                case Windows.System.VirtualKey.GamepadA:
                    e.Handled = true;
                    break;
            }
        }

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var props = e.GetCurrentPoint(this).Properties;
            if (props.IsRightButtonPressed)
            {
                e.Handled = true;
                OnBack();
            }
        }

        private void OnPreviewNavigationStarting(WebView sender, WebViewNavigationStartingEventArgs args)
        {
            Log.Dbg("OnPreviewNavigationStarting: uri={Uri}", args.Uri?.ToString() ?? "(null)");
        }

        private void OnPreviewNavigationCompleted(WebView sender, WebViewNavigationCompletedEventArgs args)
        {
            Log.Dbg("OnPreviewNavigationCompleted: isSuccess={IsSuccess}", args.IsSuccess);
        }

        public bool IsMediaFullscreen => ImageFullScreen.IsOpen || PdfFullScreen.IsOpen
            || TextEditorOverlayControl.IsOpen
            || VideoFullScreenPanel.Visibility == Visibility.Visible
            || AudioFullScreenPanel.Visibility == Visibility.Visible;

        public bool IsMediaPlayerActive => _isMediaPlayerActive;
    }
}
