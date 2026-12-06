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
        (["🇭🇰", "HK", "HONG KONG", "HONGKONG", "香港", "维港", "葵涌", "荃湾"], new("HK", "香港 · 维多利亚港", 8, 22.31, 114.17, "渡轮正穿过晚风里的霓虹海面")),
        (["🇯🇵", "JP", "TOKYO", "JAPAN", "日本", "东京", "涉谷", "秋叶原", "品川", "埼玉"], new("JP", "东京 · 涉谷夜色", 9, 35.68, 139.65, "涉谷街角的钨丝灯火依然亮着")),
        (["OSAKA", "大阪", "关西", "KANSAI"], new("JP", "大阪 · 关西港湾", 9, 34.69, 135.50, "海风掠过大阪湾的夜航灯塔")),
        (["🇸🇬", "SG", "SINGAPORE", "新加坡", "狮城"], new("SG", "新加坡 · 滨海湾", 8, 1.35, 103.82, "赤道湿润的夜风拂过海底光缆")),
        (["🇹🇼", "TW", "TAIWAN", "TAIPEI", "台湾", "台北", "彰化", "高雄", "新北"], new("TW", "台北 · 淡水河畔", 8, 25.03, 121.56, "梅雨后的街灯映着远方信号")),
        (["🇰🇷", "KR", "SEOUL", "KOREA", "韩国", "首尔", "春川"], new("KR", "首尔 · 汉江夜桥", 9, 37.57, 126.98, "江面风声把问候送向海峡彼岸")),
        (["NEW YORK", "NYC", "NEWARK", "ASHBURN", "VIRGINIA", "MIAMI", "纽约", "弗吉尼亚", "阿什本", "迈阿密", "美东"], new("US", "纽约 · 大西洋岸", -5, 40.71, -74.01, "大西洋彼岸的塔台闪烁着长波")),
        (["CHICAGO", "DALLAS", "HOUSTON", "DENVER", "芝加哥", "达拉斯", "休斯顿", "美中"], new("US", "达拉斯 · 北美腹地", -6, 32.78, -96.80, "穿过大陆脊梁的中继载波稳定回传")),
        (["🇺🇸", "US", "USA", "UNITED STATES", "LOS ANGELES", "SAN JOSE", "SEATTLE", "SAN FRANCISCO", "SILICON", "PHOENIX", "PORTLAND", "FREMONT", "旧金山", "硅谷", "洛杉矶", "西雅图", "美国", "圣何塞", "凤凰城", "波特兰", "美西"], new("US", "旧金山 · 金门雾岸", -8, 37.77, -122.42, "跨越太平洋的载波在雾中低语")),
        (["🇬🇧", "UK", "GB", "LONDON", "英国", "伦敦"], new("GB", "伦敦 · 泰晤士河", 0, 51.51, -0.13, "细雨落下时，短波塔正微微闪烁")),
        (["🇩🇪", "DE", "FRANKFURT", "GERMANY", "德国", "法兰克福", "柏林", "慕尼黑"], new("DE", "法兰克福 · 莱茵微雪", 1, 50.11, 8.68, "欧陆枢纽的冷光下跳动着温暖字节")),
        (["🇳🇱", "NL", "AMSTERDAM", "NETHERLANDS", "荷兰", "阿姆斯特丹"], new("NL", "阿姆斯特丹 · 运河畔", 1, 52.37, 4.90, "运河倒映着慢速呼吸的电波光点")),
        (["🇫🇷", "FR", "PARIS", "FRANCE", "法国", "巴黎", "马赛"], new("FR", "巴黎 · 塞纳黄昏", 1, 48.86, 2.35, "黄昏退去时，塔尖仍守望着信号")),
        (["🇨🇭", "CH", "ZURICH", "SWITZERLAND", "瑞士", "苏黎世", "日内瓦"], new("CH", "苏黎世 · 阿尔卑斯", 1, 47.37, 8.54, "雪峰之间的静谧中继线清晰如初")),
        (["🇸🇪", "SE", "STOCKHOLM", "SWEDEN", "瑞典", "斯德哥尔摩"], new("SE", "斯德哥尔摩 · 北欧群岛", 1, 59.33, 18.07, "波罗的海的寒风捎来极北的回音")),
        (["🇫🇮", "FI", "HELSINKI", "FINLAND", "芬兰", "赫尔辛基"], new("FI", "赫尔辛基 · 芬兰湾", 2, 60.17, 24.94, "冬夜的极光下，光纤与电波同步跳动")),
        (["🇮🇹", "IT", "MILAN", "ROME", "ITALY", "意大利", "米兰", "罗马"], new("IT", "米兰 · 亚平宁", 1, 45.46, 9.19, "地中海的暖流与微弱载波交汇")),
        (["🇪🇸", "ES", "MADRID", "SPAIN", "西班牙", "马德里"], new("ES", "马德里 · 伊比利亚", 1, 40.42, -3.70, "伊比利亚夜空下保持稳定握手")),
        (["🇵🇱", "PL", "WARSAW", "POLAND", "波兰", "华沙"], new("PL", "华沙 · 维斯瓦河", 1, 52.23, 21.01, "中东欧平原的信号清晰穿过夜色")),
        (["🇮🇪", "IE", "DUBLIN", "IRELAND", "爱尔兰", "都柏林"], new("IE", "都柏林 · 翡翠海湾", 0, 53.35, -6.26, "跨大西洋海缆在岸边低声嗡鸣")),
        (["🇨🇦", "CA", "TORONTO", "VANCOUVER", "MONTREAL", "CANADA", "加拿大", "温哥华", "多伦多", "蒙特利尔"], new("CA", "温哥华 · 太平洋雪松", -8, 49.28, -123.12, "松林静默，远方依然有回声")),
        (["🇦🇺", "AU", "SYDNEY", "MELBOURNE", "AUSTRALIA", "澳大利亚", "澳洲", "悉尼", "墨尔本"], new("AU", "悉尼 · 南半球海港", 10, -33.87, 151.21, "在南半球的晴空下接收来自北方的讯息")),
        (["🇳🇿", "NZ", "AUCKLAND", "NEW ZEALAND", "新西兰", "奥克兰"], new("NZ", "奥克兰 · 南太平洋", 12, -36.85, 174.76, "南十字星下的孤岛塔台依然在线")),
        (["🇮🇳", "IN", "MUMBAI", "DELHI", "INDIA", "印度", "孟买", "新德里"], new("IN", "孟买 · 阿拉伯海", 5.5, 19.08, 72.88, "季风掠过印度洋沿岸的通信站")),
        (["🇻🇳", "VN", "VIETNAM", "HANOI", "HO CHI MINH", "越南", "河内", "胡志明"], new("VN", "胡志明 · 湄公河口", 7, 10.82, 106.63, "热带夜色里保持低延迟直通")),
        (["🇹🇭", "TH", "THAILAND", "BANGKOK", "泰国", "曼谷"], new("TH", "曼谷 · 湄南河", 7, 13.76, 100.50, "南亚夜风中回传稳定的心跳包")),
        (["🇲🇾", "MY", "MALAYSIA", "KUALA LUMPUR", "马来西亚", "大马", "吉隆坡"], new("MY", "吉隆坡 · 马六甲", 8, 3.14, 101.69, "马六甲海峡畔的骨干线路畅通")),
        (["🇵🇭", "PH", "PHILIPPINES", "MANILA", "菲律宾", "马尼拉"], new("PH", "马尼拉 · 吕宋湾", 8, 14.60, 120.98, "西太平洋岛链上的信号持续回响")),
        (["🇮🇩", "ID", "INDONESIA", "JAKARTA", "印尼", "印度尼西亚", "雅加达"], new("ID", "雅加达 · 爪哇海", 7, -6.21, 106.85, "赤道南侧的海底光缆平稳运行")),
        (["🇹🇷", "TR", "TURKEY", "ISTANBUL", "土耳其", "伊斯坦布尔"], new("TR", "伊斯坦布尔 · 博斯普鲁斯", 3, 41.01, 28.98, "欧亚海峡交汇处的电波从未停歇")),
        (["🇦🇪", "AE", "DUBAI", "UAE", "阿联酋", "迪拜"], new("AE", "迪拜 · 波斯湾", 4, 25.20, 55.27, "沙漠明珠的国际海缆枢纽全速连通")),
        (["🇧🇷", "BR", "BRAZIL", "SAO PAULO", "巴西", "圣保罗"], new("BR", "圣保罗 · 南美大陆", -3, -23.55, -46.63, "跨越赤道与大洋的长距连接已锁定")),
        (["🇦🇷", "AR", "ARGENTINA", "BUENOS AIRES", "阿根廷", "布宜诺斯艾利斯"], new("AR", "布宜诺斯艾利斯 · 拉普拉塔", -3, -34.60, -58.38, "南美南端的星光下维持稳定应答")),
        (["🇲🇽", "MX", "MEXICO", "墨西哥"], new("MX", "墨西哥城 · 高原枢纽", -6, 19.43, -99.13, "高原夜空下的中继链路保持畅通")),
        (["🇿🇦", "ZA", "SOUTH AFRICA", "JOHANNESBURG", "南非", "约翰内斯堡"], new("ZA", "约翰内斯堡 · 好望角", 2, -26.20, 28.05, "非洲南端传来的微弱信号依然清晰")),
        (["🇮🇸", "IS", "REYKJAVIK", "ICELAND", "冰岛", "雷克雅未克"], new("IS", "雷克雅未克 · 极光海岸", 0, 64.15, -21.94, "极夜寒风里，地热与电波同样温热")),
        (["🇷🇺", "RU", "MOSCOW", "VORKUTA", "RUSSIA", "俄罗斯", "莫斯科", "沃尔库塔", "伯力", "圣彼得堡"], new("RU", "沃尔库塔-5 · 寒冬塔台", 3, 67.50, 64.05, "核冬天的静默雪幕中，向世界广播我爱你")),
        (["🇨🇳", "CN", "CHINA", "SHANGHAI", "BEIJING", "SHENZHEN", "GUANGZHOU", "中国", "上海", "北京", "深圳", "广州", "直连", "国内"], new("CN", "本地 · 发射塔台", 8, 31.23, 121.47, "此刻窗外的世界依然在缓慢转动"))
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
