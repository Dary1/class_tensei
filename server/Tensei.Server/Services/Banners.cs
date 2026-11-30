namespace Tensei.Server.Services;

/// <summary>Home-page banners contributed by features (e.g. an open vote).</summary>
public interface IHomeBanner
{
    (string Title, string Sub, string Link)? Banner(string studentId);
}
