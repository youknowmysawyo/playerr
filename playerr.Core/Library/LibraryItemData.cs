using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace playerr.Library;

/// <summary>
/// Один кредит исполнителя с сохранением связи отображаемого имени
/// с идентификатором исполнителя, если он известен.
/// </summary>
public sealed record ArtistCredit(string Name, string? ArtistId);

/// <summary>
/// Платформенно-независимые данные элемента музыкальной библиотеки.
/// Не содержит WPF/WinUI-объектов, визуальных свойств или анимаций.
/// </summary>
public sealed class LibraryItemData : INotifyPropertyChanged
{
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private Guid? _trackId;
    private Guid? _albumTrackId;
    private string? _albumId;
    private string? _artistId;
    private IReadOnlyList<string> _albumIds = Array.Empty<string>();
    private IReadOnlyList<string> _artistIds = Array.Empty<string>();
    private IReadOnlyList<ArtistCredit> _artistCredits = Array.Empty<ArtistCredit>();
    private bool _isAlbumEntry;
    private bool _isActive = true;
    private string? _artworkContentHash;
    private IReadOnlyList<Guid> _artworkSourceTrackIds = Array.Empty<Guid>();

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value ?? string.Empty);
    }

    public string Subtitle
    {
        get => _subtitle;
        set => SetProperty(ref _subtitle, value ?? string.Empty);
    }

    // Идентификаторы сохраняются из SQLite.
    public Guid? TrackId
    {
        get => _trackId;
        set => SetProperty(ref _trackId, value);
    }

    public Guid? AlbumTrackId
    {
        get => _albumTrackId;
        set => SetProperty(ref _albumTrackId, value);
    }

    // Одиночные идентификаторы сохранены для совместимости
    // с логикой навигации и поиска.
    public string? AlbumId
    {
        get => _albumId;
        set => SetProperty(ref _albumId, value);
    }

    public string? ArtistId
    {
        get => _artistId;
        set => SetProperty(ref _artistId, value);
    }

    // Полные наборы связей: трек может принадлежать нескольким альбомам
    // и иметь нескольких исполнителей.
    public IReadOnlyList<string> AlbumIds
    {
        get => _albumIds;
        set => SetProperty(ref _albumIds, value ?? Array.Empty<string>());
    }

    public IReadOnlyList<string> ArtistIds
    {
        get => _artistIds;
        set => SetProperty(ref _artistIds, value ?? Array.Empty<string>());
    }

    // Порядок подписей сохраняет связь имени с ArtistId.
    // Для неразрешённых подписей ArtistId остаётся null.
    public IReadOnlyList<ArtistCredit> ArtistCredits
    {
        get => _artistCredits;
        set => SetProperty(ref _artistCredits, value ?? Array.Empty<ArtistCredit>());
    }

    public bool IsAlbumEntry
    {
        get => _isAlbumEntry;
        set => SetProperty(ref _isAlbumEntry, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    // Идентификатор содержимого обложки — данные, не само UI-изображение.
    public string? ArtworkContentHash
    {
        get => _artworkContentHash;
        set => SetProperty(ref _artworkContentHash, value);
    }

    // Композиции альбома, из файлов которых можно получить встроенную обложку.
    public IReadOnlyList<Guid> ArtworkSourceTrackIds
    {
        get => _artworkSourceTrackIds;
        set => SetProperty(ref _artworkSourceTrackIds, value ?? Array.Empty<Guid>());
    }

    public LibraryItemData()
    {
    }

    public LibraryItemData(
        string title,
        string subtitle,
        bool isActive = true,
        string? albumId = null,
        string? artistId = null,
        bool isAlbumEntry = false,
        Guid? trackId = null,
        IReadOnlyList<string>? artistIds = null,
        IReadOnlyList<string>? albumIds = null,
        Guid? albumTrackId = null)
    {
        _title = title ?? string.Empty;
        _subtitle = subtitle ?? string.Empty;
        _isActive = isActive;
        _albumId = albumId;
        _artistId = artistId;
        _isAlbumEntry = isAlbumEntry;
        _trackId = trackId;
        _albumTrackId = albumTrackId;

        _artistIds = artistIds ??
            (string.IsNullOrWhiteSpace(artistId)
                ? Array.Empty<string>()
                : new[] { artistId });

        _albumIds = albumIds ??
            (string.IsNullOrWhiteSpace(albumId)
                ? Array.Empty<string>()
                : new[] { albumId });
    }

    private bool SetProperty<T>(
        ref T field,
        T value,
        [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        PropertyChanged?.Invoke(
            this,
            new PropertyChangedEventArgs(propertyName));

        return true;
    }
}
