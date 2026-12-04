namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>EPG source of a channel.</summary>
public enum EpgSource
{
    /// <summary>No guide data.</summary>
    None,

    /// <summary>ARD program guide (programm-api.ard.de).</summary>
    Ard,

    /// <summary>ZDF program guide (api.zdf.de, public web token read from zdf.de).</summary>
    Zdf,

    /// <summary>XMLTV delivered by a user-defined source.</summary>
    Source
}

/// <summary>A built-in catalog entry.</summary>
/// <param name="Id">Unique id.</param>
/// <param name="Name">Default name.</param>
/// <param name="Url">Official primary URL (HLS).</param>
/// <param name="Fallbacks">Official fallback URLs of the same broadcaster.</param>
/// <param name="Logo">Logo URL.</param>
/// <param name="Epg">EPG source.</param>
/// <param name="EpgKey">Channel id inside the EPG source.</param>
/// <param name="Category">Optional category for all programmes (e.g. "Kinder").</param>
/// <param name="EnabledByDefault">Visible by default.</param>
public sealed record CatalogChannel(
    string Id,
    string Name,
    string Url,
    string[] Fallbacks,
    string Logo,
    EpgSource Epg,
    string EpgKey,
    string? Category = null,
    bool EnabledByDefault = true);

/// <summary>
/// Curated list of German public broadcasters (free-to-air). Only official livestreams of the broadcasters
/// themselves (URLs as published by the ARD Mediathek API and the ARD/ZDF CDNs, checked 2026-12-03).
/// Most streams are geo-restricted to Germany (some to DACH).
/// </summary>
public static class ChannelCatalog
{
    /// <summary>Catalog version. Increase when channels are added.</summary>
    public const int Version = 1;

    private const string Wiki = "https://upload.wikimedia.org/wikipedia/commons/thumb/";

    /// <summary>Gets the catalog in default order.</summary>
    public static IReadOnlyList<CatalogChannel> Channels { get; } =
    [
        new("daserste", "Das Erste", "https://daserste-live.ard-mcdn.de/daserste/live/hls/de/master.m3u8",
            ["https://daserste-live.ard-mcdn.de/daserste/live/hls/int/master.m3u8"],
            Wiki + "d/d1/ARD_Dachmarke_2014.svg/960px-ARD_Dachmarke_2014.svg.png", EpgSource.Ard, "daserste"),
        new("zdf", "ZDF", "https://zdf-hls-15.akamaized.net/hls/live/2016498/de/high/master.m3u8",
            [],
            Wiki + "c/c1/ZDF_logo.svg/960px-ZDF_logo.svg.png", EpgSource.Zdf, "ZDF"),
        new("ndr", "NDR Niedersachsen", "https://mcdn.ndr.de/ndr/hls/ndr_fs/ndr_nds/master.m3u8",
            [],
            Wiki + "e/e9/Logo_NDR_Fernsehen_2017.svg/960px-Logo_NDR_Fernsehen_2017.svg.png", EpgSource.Ard, "ndr"),
        new("radiobremen", "Radio Bremen TV", "https://rbhlslive.akamaized.net/hls/live/2020435/rbfs/master.m3u8",
            [],
            Wiki + "f/fd/RB_TV_Logo.svg/960px-RB_TV_Logo.svg.png", EpgSource.Ard, "radiobremen"),
        new("3sat", "3sat", "https://zdf-hls-18.akamaized.net/hls/live/2016501/dach/high/master.m3u8",
            [],
            Wiki + "8/81/3sat_2019.svg/960px-3sat_2019.svg.png", EpgSource.Ard, "3sat"),
        new("arte", "arte", "https://arteliveext.akamaized.net/hls/live/2030993/artelive_de/index.m3u8",
            ["https://artesimulcast.akamaized.net/hls/live/2030993/artelive_de/index.m3u8"],
            Wiki + "e/ee/Arte_Logo_2026.svg/960px-Arte_Logo_2026.svg.png", EpgSource.Ard, "arte"),
        new("zdfneo", "ZDFneo", "https://zdf-hls-16.akamaized.net/hls/live/2016499/de/high/master.m3u8",
            [],
            Wiki + "8/8c/ZDFneo2017_Logo.svg/960px-ZDFneo2017_Logo.svg.png", EpgSource.Zdf, "ZDFneo"),
        new("zdfinfo", "ZDFinfo", "https://zdf-hls-17.akamaized.net/hls/live/2016500/de/high/master.m3u8",
            [],
            Wiki + "3/34/ZDFinfo_2011.svg/960px-ZDFinfo_2011.svg.png", EpgSource.Zdf, "ZDFinfo"),
        new("one", "ONE", "https://mcdn-one.ard.de/ardone/hls/master.m3u8",
            [],
            Wiki + "3/3d/One_2022.svg/960px-One_2022.svg.png", EpgSource.Ard, "one"),
        new("phoenix", "phoenix", "https://zdf-hls-19.akamaized.net/hls/live/2016502/de/high/master.m3u8",
            [],
            Wiki + "b/be/Phoenix_von_ARD_und_ZDF_Logo_11.2026.svg/960px-Phoenix_von_ARD_und_ZDF_Logo_11.2026.svg.png", EpgSource.Ard, "phoenix"),
        new("tagesschau24", "tagesschau24", "https://tagesschau-live.ard-mcdn.de/tagesschau/live/hls/de/master.m3u8",
            ["https://tagesschau.akamaized.net/hls/live/2020115/tagesschau/tagesschau_1/master.m3u8"],
            Wiki + "2/24/Tagesschau24-2012.svg/960px-Tagesschau24-2012.svg.png", EpgSource.Ard, "tagesschau24", "Nachrichten"),
        new("kika", "KiKA", "https://kika-live.ard-mcdn.de/kika/live/hls/de/master.m3u8",
            ["https://kikageohls.akamaized.net/hls/live/2022693/livetvkika_de/master.m3u8"],
            Wiki + "f/f5/Kika_2012.svg/960px-Kika_2012.svg.png", EpgSource.Ard, "kika", "Kinder"),
        new("alpha", "ARD alpha", "https://mcdn.br.de/br/fs/ard_alpha/hls/de/master.m3u8",
            [],
            Wiki + "4/4b/ARD_alpha.svg/960px-ARD_alpha.svg.png", EpgSource.Ard, "alpha"),
        new("wdr", "WDR", "https://wdr-live.ard-mcdn.de/wdr/live/hls/de/master.m3u8",
            [],
            Wiki + "2/22/WDR_Fernsehen_Logo_2018.svg/960px-WDR_Fernsehen_Logo_2018.svg.png", EpgSource.Ard, "wdr"),
        new("br", "BR", "https://mcdn.br.de/br/fs/bfs_sued/hls/de/master.m3u8",
            [],
            Wiki + "5/51/Logo_Bayerischer_Rundfunk_2024.svg/960px-Logo_Bayerischer_Rundfunk_2024.svg.png", EpgSource.Ard, "br"),
        new("hr", "HR", "https://hr-live.ard-mcdn.de/hr/live/hls/de/master.m3u8",
            ["https://hrhls.akamaized.net/hls/live/2024525/hrhls/index.m3u8"],
            Wiki + "e/ea/HR-Fernsehen_Logo_2023.svg/960px-HR-Fernsehen_Logo_2023.svg.png", EpgSource.Ard, "hr"),
        new("mdr", "MDR", "https://mdr-live.ard-mcdn.de/mdr/live/hls/de/master.m3u8",
            ["https://mdrtvsnhls.akamaized.net/hls/live/2016928/mdrtvsn/index.m3u8"],
            Wiki + "6/61/MDR_Logo_2017.svg/960px-MDR_Logo_2017.svg.png", EpgSource.Ard, "mdr"),
        new("rbb", "rbb", "https://rbb-live.ard-mcdn.de/rbb/brandenburg/hls/de/master.m3u8",
            ["https://rbb-hls-brandenburg.akamaized.net/hls/live/2017825/rbb_brandenburg/master.m3u8"],
            Wiki + "e/ec/Rbb_Fernsehen_Logo_2017.08.svg/960px-Rbb_Fernsehen_Logo_2017.08.svg.png", EpgSource.Ard, "rbb"),
        new("swr", "SWR", "https://mcdn.swr.de/swr/swrbwd/master.m3u8",
            ["https://swrbwd-hls.akamaized.net/hls/live/2018672/swrbwd/master.m3u8"],
            Wiki + "2/26/SWR_Logo_2023.svg/960px-SWR_Logo_2023.svg.png", EpgSource.Ard, "swr"),
        new("sr", "SR", "https://sr-live.ard-mcdn.de/sr/live/hls/de/master.m3u8",
            ["https://srfs.akamaized.net/hls/live/689649/srfsgeo/index.m3u8"],
            Wiki + "9/9c/SR_Fernsehen_Logo_2023.svg/960px-SR_Fernsehen_Logo_2023.svg.png", EpgSource.Ard, "sr"),
        // DW currently offers no German-language livestream (ARD Mediathek has no URL for DW, dw.com only
        // "DW English"), therefore the English programme, hidden by default.
        new("dw", "DW (English)", "https://dwamdstream101.akamaized.net/hls/live/2015524/dwstream101/master.m3u8",
            ["https://dwamdstream102.akamaized.net/hls/live/2015525/dwstream102/master.m3u8"],
            Wiki + "7/75/Deutsche_Welle_symbol_2012.svg/960px-Deutsche_Welle_symbol_2012.svg.png", EpgSource.None, string.Empty,
            null, false),
    ];

    /// <summary>Finds a catalog channel by id.</summary>
    /// <param name="id">Channel id.</param>
    /// <returns>The catalog entry or null.</returns>
    public static CatalogChannel? Find(string id)
        => Channels.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
}
