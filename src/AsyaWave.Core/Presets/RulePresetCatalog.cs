using AsyaWave.Core.Models;

namespace AsyaWave.Core.Presets;

public sealed record OnlineRulePreset(
    string Id,
    string Name,
    string DisplayName,
    string SourceGroup,
    string Url,
    RuleSetBehavior Behavior,
    RuleSetFormat Format,
    string DefaultTargetHint,
    string Description,
    string[] SamplePatterns);

public sealed record GeoRulePreset(
    string Code,
    string Label,
    string Category,
    RuleKind Kind,
    string DefaultTargetHint,
    string Description);

/// <summary>
/// Curated online rulesets (MetaCubeX .mrs, Loyalsoldier, ACL4SSR) and GEOSITE/GEOIP catalog
/// modeled on ClashAndroid's battle-tested rule_presets.dart.
/// </summary>
public static class RulePresetCatalog
{
    private const string MetaBase = "https://fastly.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@meta/geo/geosite";
    private const string LoyalBase = "https://raw.githubusercontent.com/Loyalsoldier/clash-rules/release";
    private const string AclBase = "https://raw.githubusercontent.com/ACL4SSR/ACL4SSR/master/Clash/Ruleset";

    public static readonly IReadOnlyList<OnlineRulePreset> OnlinePresets =
    [
        // MetaCubeX Binary .mrs (fastest & lowest memory for Mihomo)
        new("rs-meta-ads", "meta-ads", "广告与跟踪过滤 (.mrs)", "MetaCubeX .MRS", $"{MetaBase}/category-ads-all.mrs",
            RuleSetBehavior.Domain, RuleSetFormat.Mrs, "REJECT", "全量广告与追踪器二进制规则集",
            ["doubleclick.net", "googlesyndication.com", "adservice.google.com"]),
        new("rs-meta-ai", "meta-ai", "AI 服务合集 (.mrs)", "MetaCubeX .MRS", $"{MetaBase}/category-ai-!cn.mrs",
            RuleSetBehavior.Domain, RuleSetFormat.Mrs, "@proxy", "OpenAI / Claude / Gemini / Perplexity / Cursor",
            ["openai.com", "chatgpt.com", "claude.ai", "anthropic.com", "gemini.google.com", "perplexity.ai"]),
        new("rs-meta-github", "meta-github", "GitHub 开发者 (.mrs)", "MetaCubeX .MRS", $"{MetaBase}/github.mrs",
            RuleSetBehavior.Domain, RuleSetFormat.Mrs, "@proxy", "GitHub / Raw / Copilot / Packages",
            ["github.com", "githubusercontent.com", "github.io"]),
        new("rs-meta-youtube", "meta-youtube", "YouTube 流媒体 (.mrs)", "MetaCubeX .MRS", $"{MetaBase}/youtube.mrs",
            RuleSetBehavior.Domain, RuleSetFormat.Mrs, "@proxy", "YouTube 与 Google Video 媒体域",
            ["youtube.com", "youtu.be", "googlevideo.com"]),
        new("rs-meta-google", "meta-google", "Google 全系 (.mrs)", "MetaCubeX .MRS", $"{MetaBase}/google.mrs",
            RuleSetBehavior.Domain, RuleSetFormat.Mrs, "@proxy", "Google 搜索 / Gmail / Drive / Cloud",
            ["google.com", "gmail.com", "gstatic.com"]),
        new("rs-meta-telegram", "meta-telegram", "Telegram 通讯 (.mrs)", "MetaCubeX .MRS", $"{MetaBase}/telegram.mrs",
            RuleSetBehavior.Domain, RuleSetFormat.Mrs, "@proxy", "Telegram 消息与媒体域",
            ["telegram.org", "t.me"]),
        new("rs-meta-cn", "meta-cn", "国内直连域名 (.mrs)", "MetaCubeX .MRS", $"{MetaBase}/cn.mrs",
            RuleSetBehavior.Domain, RuleSetFormat.Mrs, "DIRECT", "中国大陆常见站点直连",
            ["baidu.com", "bilibili.com", "zhihu.com", "qq.com", "taobao.com", "weixin.qq.com"]),

        // Loyalsoldier
        new("rs-loyal-reject", "loyal-reject", "Loyalsoldier 广告拦截", "Loyalsoldier", $"{LoyalBase}/reject.txt",
            RuleSetBehavior.Domain, RuleSetFormat.Yaml, "REJECT", "拦截广告、统计、跟踪用的域名",
            ["doubleclick.net", "googleadservices.com"]),
        new("rs-loyal-proxy", "loyal-proxy", "Loyalsoldier 代理域名", "Loyalsoldier", $"{LoyalBase}/proxy.txt",
            RuleSetBehavior.Domain, RuleSetFormat.Yaml, "@proxy", "常见需代理域名",
            ["google.com", "github.com", "twitter.com"]),
        new("rs-loyal-direct", "loyal-direct", "Loyalsoldier 国内直连", "Loyalsoldier", $"{LoyalBase}/direct.txt",
            RuleSetBehavior.Domain, RuleSetFormat.Yaml, "DIRECT", "国内常见域名直连",
            ["baidu.com", "jd.com", "alipay.com"]),
        new("rs-loyal-private", "loyal-private", "Loyalsoldier 内网地址", "Loyalsoldier", $"{LoyalBase}/private.txt",
            RuleSetBehavior.Domain, RuleSetFormat.Yaml, "DIRECT", "局域网与本机保留地址",
            ["localhost", "local"]),
        new("rs-loyal-gfw", "loyal-gfw", "Loyalsoldier GFW 名单", "Loyalsoldier", $"{LoyalBase}/gfw.txt",
            RuleSetBehavior.Domain, RuleSetFormat.Yaml, "@proxy", "GFW 被屏蔽域名名单",
            ["wikipedia.org", "reddit.com"]),
        new("rs-loyal-apple", "loyal-apple", "Loyalsoldier Apple 服务", "Loyalsoldier", $"{LoyalBase}/apple.txt",
            RuleSetBehavior.Domain, RuleSetFormat.Yaml, "DIRECT", "苹果服务域名，国内直连通常更快",
            ["apple.com", "icloud.com"]),
        new("rs-loyal-cncidr", "loyal-cncidr", "Loyalsoldier 国内 IP 段", "Loyalsoldier", $"{LoyalBase}/cncidr.txt",
            RuleSetBehavior.IpCidr, RuleSetFormat.Yaml, "DIRECT", "中国大陆 IP 段按 IP 直连",
            ["114.114.114.114"]),
        new("rs-loyal-lancidr", "loyal-lancidr", "Loyalsoldier 内网 IP 段", "Loyalsoldier", $"{LoyalBase}/lancidr.txt",
            RuleSetBehavior.IpCidr, RuleSetFormat.Yaml, "DIRECT", "192.168 / 10. / 172.16 局域网段",
            ["192.168."]),
        new("rs-loyal-telegramcidr", "loyal-telegramcidr", "Loyalsoldier Telegram IP", "Loyalsoldier", $"{LoyalBase}/telegramcidr.txt",
            RuleSetBehavior.IpCidr, RuleSetFormat.Yaml, "@proxy", "Telegram 服务器 IP 段",
            ["149.154."]),

        // ACL4SSR
        new("rs-acl-openai", "acl-openai", "ACL4SSR OpenAI / ChatGPT", "ACL4SSR", $"{AclBase}/OpenAi.list",
            RuleSetBehavior.Classical, RuleSetFormat.Text, "@proxy", "OpenAI 与 ChatGPT 细分规则",
            ["openai.com", "chatgpt.com", "oaistatic.com"]),
        new("rs-acl-claude", "acl-claude", "ACL4SSR Anthropic Claude", "ACL4SSR", $"{AclBase}/ClaudeAI.list",
            RuleSetBehavior.Classical, RuleSetFormat.Text, "@proxy", "Claude / Anthropic 相关域名",
            ["claude.ai", "anthropic.com"]),
        new("rs-acl-netflix", "acl-netflix", "ACL4SSR Netflix", "ACL4SSR", $"{AclBase}/Netflix.list",
            RuleSetBehavior.Classical, RuleSetFormat.Text, "@proxy", "Netflix 流媒体域名",
            ["netflix.com", "nflxvideo.net"]),
        new("rs-acl-disney", "acl-disney", "ACL4SSR Disney+", "ACL4SSR", $"{AclBase}/DisneyPlus.list",
            RuleSetBehavior.Classical, RuleSetFormat.Text, "@proxy", "Disney+ 流媒体域名",
            ["disneyplus.com"]),
        new("rs-acl-spotify", "acl-spotify", "ACL4SSR Spotify", "ACL4SSR", $"{AclBase}/Spotify.list",
            RuleSetBehavior.Classical, RuleSetFormat.Text, "@proxy", "Spotify 音乐服务域名",
            ["spotify.com"]),
        new("rs-acl-steam", "acl-steam", "ACL4SSR Steam 游戏", "ACL4SSR", $"{AclBase}/Steam.list",
            RuleSetBehavior.Classical, RuleSetFormat.Text, "@proxy", "Steam 商店与社区",
            ["steampowered.com", "steamcommunity.com"]),
        new("rs-acl-microsoft", "acl-microsoft", "ACL4SSR 微软服务", "ACL4SSR", $"{AclBase}/Microsoft.list",
            RuleSetBehavior.Classical, RuleSetFormat.Text, "DIRECT", "Windows / Office / 微软账号",
            ["microsoft.com", "live.com"])
    ];

    public static readonly IReadOnlyList<GeoRulePreset> GeoPresets =
    [
        // AI
        new("openai", "OpenAI / ChatGPT", "AI", RuleKind.GeoSite, "@proxy", "ChatGPT 与 OpenAI API"),
        new("anthropic", "Anthropic Claude", "AI", RuleKind.GeoSite, "@proxy", "Claude 与 Anthropic API"),
        new("category-ai-!cn", "境外 AI 合集", "AI", RuleKind.GeoSite, "@proxy", "Gemini / Perplexity / Cursor 等"),
        new("huggingface", "Hugging Face", "AI", RuleKind.GeoSite, "@proxy", "模型与数据集平台"),

        // 厂商
        new("github", "GitHub", "厂商", RuleKind.GeoSite, "@proxy", "代码托管与 Raw / Copilot"),
        new("google", "Google 全系", "厂商", RuleKind.GeoSite, "@proxy", "搜索、Gmail、Drive、地图"),
        new("microsoft", "微软 Microsoft", "厂商", RuleKind.GeoSite, "DIRECT", "Windows 更新、Office、微软账号"),
        new("apple", "苹果 Apple", "厂商", RuleKind.GeoSite, "DIRECT", "App Store、iCloud 与苹果服务"),
        new("cloudflare", "Cloudflare", "厂商", RuleKind.GeoSite, "@proxy", "CDN 与 Workers"),

        // 流媒体
        new("youtube", "YouTube", "流媒体", RuleKind.GeoSite, "@proxy", "YouTube 视频"),
        new("netflix", "Netflix", "流媒体", RuleKind.GeoSite, "@proxy", "Netflix 流媒体"),
        new("disney", "Disney+", "流媒体", RuleKind.GeoSite, "@proxy", "Disney+ 流媒体"),
        new("spotify", "Spotify", "流媒体", RuleKind.GeoSite, "@proxy", "Spotify 音乐"),
        new("bilibili", "哔哩哔哩 B站", "流媒体", RuleKind.GeoSite, "DIRECT", "国内视频直连"),

        // 社交 & 游戏
        new("telegram", "Telegram", "社交", RuleKind.GeoSite, "@proxy", "即时通讯"),
        new("twitter", "Twitter / X", "社交", RuleKind.GeoSite, "@proxy", "社交平台"),
        new("discord", "Discord", "社交", RuleKind.GeoSite, "@proxy", "语音与社区"),
        new("steam", "Steam", "游戏", RuleKind.GeoSite, "@proxy", "Steam 商店与社区"),

        // 国内 & 拦截
        new("cn", "中国大陆域名 (GEOSITE)", "国内", RuleKind.GeoSite, "DIRECT", "国内常见站点直连"),
        new("cn", "中国大陆 IP (GEOIP)", "国内", RuleKind.GeoIp, "DIRECT", "国内 IP 段离线直连"),
        new("private", "内网 / 保留地址", "国内", RuleKind.GeoSite, "DIRECT", "局域网域名直连"),
        new("category-ads-all", "全量广告拦截", "拦截", RuleKind.GeoSite, "REJECT", "广告与追踪器域名拦截")
    ];

    public static RuleSetSource ToRuleSetSource(OnlineRulePreset preset) => new()
    {
        Id = preset.Id,
        Name = preset.Name,
        DisplayName = preset.DisplayName,
        Url = preset.Url,
        Behavior = preset.Behavior,
        Format = preset.Format,
        SourceTag = preset.SourceGroup,
        Description = preset.Description,
        IsBuiltInPreset = true,
        SamplePatterns = [.. preset.SamplePatterns]
    };
}
