using AsyaWave.Core.Models;

namespace AsyaWave.Core.Parsers;

public readonly record struct CityGeoProfile(
    string RegionCode,
    string CityLabel,
    double UtcOffsetHours,
    double Latitude,
    double Longitude,
    string PoeticWhisper);

public readonly record struct CityAtmosphere(
    string LocalTimeText,
    string PhaseLabel,
    string HorizonHex,
    string CoordinatesText,
    string PoeticLine);

public static class RegionGeoCatalog
{
    private static readonly (string[] Tokens, CityGeoProfile Profile)[] Entries =
    [
        (["🇭🇰", "HK", "HONG KONG", "HONGKONG", "香港", "维港", "葵涌"], new("HK", "香港 · 维多利亚港", 8, 22.31, 114.17, "渡轮正穿过晚风里的霓虹海面")),
        (["🇯🇵", "JP", "TOKYO", "OSAKA", "JAPAN", "日本", "东京", "大阪", "涉谷", "秋叶原"], new("JP", "东京 · 涉谷夜色", 9, 35.68, 139.65, "涉谷街角的钨丝灯火依然亮着")),
        (["🇸🇬", "SG", "SINGAPORE", "新加坡", "狮城"], new("SG", "新加坡 · 滨海湾", 8, 1.35, 103.82, "赤道湿润的夜风拂过海底光缆")),
        (["🇹🇼", "TW", "TAIWAN", "TAIPEI", "台湾", "台北", "彰化"], new("TW", "台北 · 淡水河畔", 8, 25.03, 121.56, "梅雨后的街灯映着远方信号")),
        (["🇺🇸", "US", "USA", "UNITED STATES", "LOS ANGELES", "SAN JOSE", "SEATTLE", "NEW YORK", "SAN FRANCISCO", "旧金山", "硅谷", "洛杉矶", "西雅图", "美国", "圣何塞"], new("US", "旧金山 · 金门雾岸", -8, 37.77, -122.42, "跨越太平洋的载波在雾中低语")),
        (["🇬🇧", "UK", "GB", "LONDON", "英国", "伦敦"], new("GB", "伦敦 · 泰晤士河", 0, 51.51, -0.13, "细雨落下时，短波塔正微微闪烁")),
        (["🇩🇪", "DE", "FRANKFURT", "GERMANY", "德国", "法兰克福"], new("DE", "法兰克福 · 莱茵微雪", 1, 50.11, 8.68, "欧陆枢纽的冷光下跳动着温暖字节")),
        (["🇳🇱", "NL", "AMSTERDAM", "NETHERLANDS", "荷兰", "阿姆斯特丹"], new("NL", "阿姆斯特丹 · 运河畔", 1, 52.37, 4.90, "运河倒映着慢速呼吸的电波光点")),
        (["🇰🇷", "KR", "SEOUL", "KOREA", "韩国", "首尔"], new("KR", "首尔 · 汉江夜桥", 9, 37.57, 126.98, "江面风声把问候送向海峡彼岸")),
        (["🇫🇷", "FR", "PARIS", "FRANCE", "法国", "巴黎"], new("FR", "巴黎 · 塞纳黄昏", 1, 48.86, 2.35, "黄昏退去时，塔尖仍守望着信号")),
        (["🇨🇦", "CA", "TORONTO", "VANCOUVER", "CANADA", "加拿大", "温哥华"], new("CA", "温哥华 · 太平洋雪松", -8, 49.28, -123.12, "松林静默，远方依然有回声")),
        (["🇦🇺", "AU", "SYDNEY", "AUSTRALIA", "澳大利亚", "澳洲", "悉尼"], new("AU", "悉尼 · 南半球海港", 10, -33.87, 151.21, "在南半球的晴空下接收来自北方的讯息")),
        (["🇮🇸", "IS", "REYKJAVIK", "ICELAND", "冰岛", "雷克雅未克"], new("IS", "雷克雅未克 · 极光海岸", 0, 64.15, -21.94, "极夜寒风里，地热与电波同样温热")),
        (["🇷🇺", "RU", "MOSCOW", "VORKUTA", "RUSSIA", "俄罗斯", "莫斯科", "沃尔库塔"], new("RU", "沃尔库塔-5 · 寒冬塔台", 3, 67.50, 64.05, "核冬天的静默雪幕中，向世界广播我爱你")),
        (["🇨🇳", "CN", "CHINA", "SHANGHAI", "BEIJING", "中国", "直连", "国内"], new("CN", "本地 · 发射塔台", 8, 31.23, 121.47, "此刻窗外的世界依然在缓慢转动"))
    ];

    public static CityGeoProfile Resolve(string name, string server)
    {
        var haystack = $"{name} {server}".ToUpperInvariant();
        // Split into clean word/delimiter tokens so 2-letter codes like "AU" never false-match words like "aurora"!
        var words = new HashSet<string>(
            haystack.Split([' ', '.', '-', '_', '/', ':', '·', '|', '[', ']', '(', ')'], StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase);

        foreach (var (tokens, profile) in Entries)
        {
            foreach (var token in tokens)
            {
                bool isShortAsciiCode = token.Length <= 2 && token.All(c => c is >= 'A' and <= 'Z');
                if (isShortAsciiCode ? words.Contains(token) : haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return profile;
            }
        }

        int hash = Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(server + name));
        double offset = (hash % 23) - 11;
        double lat = ((hash / 17) % 100) - 35;
        double lon = ((hash / 31) % 300) - 150;
        return new CityGeoProfile("UN", "远方中继站", offset, Math.Round(lat, 2), Math.Round(lon, 2), "在冰冷的路由表深处，依然有人倾听信号");
    }

    public static CityAtmosphere ComputeAtmosphere(ProxyNode node, DateTimeOffset utcNow)
    {
        var local = utcNow.ToOffset(TimeSpan.FromHours(Math.Clamp(node.UtcOffsetHours, -12, 14)));
        int h = local.Hour;
        var (phase, hex) = h switch
        {
            >= 5 and < 8 => ("破晓微光", "#E8B598"),
            >= 8 and < 16 => ("冷昼清风", "#8EC5D6"),
            >= 16 and < 19 => ("黄昏暮色", "#FF5E3A"),
            >= 19 and < 23 => ("万家灯火", "#F3B87E"),
            _ => ("深夜塔灯", "#FF5E3A")
        };

        string latDir = node.Latitude >= 0 ? "N" : "S";
        string lonDir = node.Longitude >= 0 ? "E" : "W";
        string coords = $"{Math.Abs(node.Latitude):0.00}°{latDir} · {Math.Abs(node.Longitude):0.00}°{lonDir}";
        var profile = Resolve(node.Name, node.Server);
        return new CityAtmosphere(
            local.ToString("HH:mm"),
            phase,
            hex,
            coords,
            $"{coords} · {node.CityLabel} {local:HH:mm} · {profile.PoeticWhisper}");
    }
}
