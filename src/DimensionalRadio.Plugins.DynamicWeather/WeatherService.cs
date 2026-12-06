using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DimensionalRadio.Plugins.DynamicWeather;

/// <summary>天气视觉大类，用于驱动粒子渲染器和昼夜主题渐变。</summary>
internal enum WeatherKind
{
    Clear,
    PartlyCloudy,
    Cloudy,
    Fog,
    LightRain,
    HeavyRain,
    Thunderstorm,
    Snow,
    Sleet
}

/// <summary>未来单日预报。</summary>
internal sealed record DailyForecastItem(
    string DayLabel,
    WeatherKind Kind,
    string Summary,
    int TempMax,
    int TempMin,
    int PrecipChance);

/// <summary>完整的天气快照，支持本地缓存序列化。</summary>
internal sealed record WeatherSnapshot(
    string CityName,
    double Latitude,
    double Longitude,
    double Temperature,
    double ApparentTemperature,
    int Humidity,
    double WindSpeedKmh,
    string WindDirection,
    int WeatherCode,
    WeatherKind Kind,
    string ConditionText,
    bool IsDay,
    int TodayMax,
    int TodayMin,
    int PrecipChance,
    int? Aqi,
    string AqiLabel,
    IReadOnlyList<DailyForecastItem> Daily,
    DateTime UpdatedAt);

/// <summary>
/// 面向中国内地优化的免 Key 天气数据服务：
/// 1. 内置国内 90+ 常用城市经纬度速查表，中文城市名零延迟解析；
/// 2. 自动定位优先走国内直连节点（太平洋 IP / useragentinfo），失败再回退国际节点；
/// 3. 天气与空气质量走 Open-Meteo（免 Key、内置 CMA 中国气象局融合模型），并保留本地缓存秒开。
/// </summary>
internal sealed class WeatherService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "dynamic-weather-cache.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // 中国主要直辖市、省会、热门地级市及港澳台经纬度速查表
    private static readonly Dictionary<string, (string Name, double Lat, double Lon)> ChinaCities =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["北京"] = ("北京", 39.9042, 116.4074),
            ["上海"] = ("上海", 31.2304, 121.4737),
            ["天津"] = ("天津", 39.0842, 117.2009),
            ["重庆"] = ("重庆", 29.5630, 106.5516),
            ["广州"] = ("广州", 23.1291, 113.2644),
            ["深圳"] = ("深圳", 22.5431, 114.0579),
            ["成都"] = ("成都", 30.5728, 104.0668),
            ["杭州"] = ("杭州", 30.2741, 120.1551),
            ["南京"] = ("南京", 32.0603, 118.7969),
            ["武汉"] = ("武汉", 30.5928, 114.3055),
            ["西安"] = ("西安", 34.3416, 108.9398),
            ["苏州"] = ("苏州", 31.2989, 120.5853),
            ["长沙"] = ("长沙", 28.2282, 112.9388),
            ["郑州"] = ("郑州", 34.7466, 113.6254),
            ["青岛"] = ("青岛", 36.0671, 120.3826),
            ["厦门"] = ("厦门", 24.4798, 118.0894),
            ["福州"] = ("福州", 26.0745, 119.2965),
            ["宁波"] = ("宁波", 29.8683, 121.5440),
            ["无锡"] = ("无锡", 31.4912, 120.3119),
            ["合肥"] = ("合肥", 31.8206, 117.2272),
            ["济南"] = ("济南", 36.6512, 117.1201),
            ["大连"] = ("大连", 38.9140, 121.6147),
            ["沈阳"] = ("沈阳", 41.8057, 123.4315),
            ["长春"] = ("长春", 43.8171, 125.3235),
            ["哈尔滨"] = ("哈尔滨", 45.8038, 126.5350),
            ["石家庄"] = ("石家庄", 38.0428, 114.5149),
            ["太原"] = ("太原", 37.8706, 112.5489),
            ["呼和浩特"] = ("呼和浩特", 40.8426, 111.7492),
            ["南昌"] = ("南昌", 28.6829, 115.8582),
            ["南宁"] = ("南宁", 22.8170, 108.3665),
            ["海口"] = ("海口", 20.0440, 110.1999),
            ["三亚"] = ("三亚", 18.2528, 109.5119),
            ["贵阳"] = ("贵阳", 26.6470, 106.6302),
            ["昆明"] = ("昆明", 24.8801, 102.8329),
            ["拉萨"] = ("拉萨", 29.6500, 91.1000),
            ["兰州"] = ("兰州", 36.0611, 103.8343),
            ["西宁"] = ("西宁", 36.6171, 101.7782),
            ["银川"] = ("银川", 38.4872, 106.2309),
            ["乌鲁木齐"] = ("乌鲁木齐", 43.8256, 87.6168),
            ["东莞"] = ("东莞", 23.0207, 113.7518),
            ["佛山"] = ("佛山", 23.0215, 113.1214),
            ["珠海"] = ("珠海", 22.2710, 113.5767),
            ["惠州"] = ("惠州", 23.1118, 114.4162),
            ["中山"] = ("中山", 22.5176, 113.3928),
            ["汕头"] = ("汕头", 23.3541, 116.6820),
            ["温州"] = ("温州", 27.9938, 120.6994),
            ["嘉兴"] = ("嘉兴", 30.7468, 120.7555),
            ["绍兴"] = ("绍兴", 30.0298, 120.5802),
            ["金华"] = ("金华", 29.0791, 119.6474),
            ["台州"] = ("台州", 28.6564, 121.4208),
            ["常州"] = ("常州", 31.8112, 119.9741),
            ["南通"] = ("南通", 31.9802, 120.8943),
            ["徐州"] = ("徐州", 34.2044, 117.2858),
            ["扬州"] = ("扬州", 32.3942, 119.4129),
            ["泉州"] = ("泉州", 24.8741, 118.6757),
            ["烟台"] = ("烟台", 37.4638, 121.4479),
            ["潍坊"] = ("潍坊", 36.7069, 119.1618),
            ["威海"] = ("威海", 37.5131, 122.1204),
            ["洛阳"] = ("洛阳", 34.6197, 112.4540),
            ["宜昌"] = ("宜昌", 30.6919, 111.2865),
            ["襄阳"] = ("襄阳", 32.0090, 112.1224),
            ["株洲"] = ("株洲", 27.8274, 113.1338),
            ["桂林"] = ("桂林", 25.2736, 110.2900),
            ["绵阳"] = ("绵阳", 31.4675, 104.6791),
            ["丽江"] = ("丽江", 26.8550, 100.2278),
            ["大理"] = ("大理", 25.6065, 100.2676),
            ["保定"] = ("保定", 38.8740, 115.4646),
            ["唐山"] = ("唐山", 39.6309, 118.1802),
            ["秦皇岛"] = ("秦皇岛", 39.9354, 119.6005),
            ["芜湖"] = ("芜湖", 31.3529, 118.4331),
            ["香港"] = ("香港", 22.3193, 114.1694),
            ["澳门"] = ("澳门", 22.1987, 113.5439),
            ["台北"] = ("台北", 25.0330, 121.5654),
            ["高雄"] = ("高雄", 22.6273, 120.3014),
            ["台中"] = ("台中", 24.1477, 120.6736),
            ["东京"] = ("东京", 35.6762, 139.6503),
            ["大阪"] = ("大阪", 34.6937, 135.5023),
            ["秋叶原"] = ("东京", 35.7023, 139.7745),
            ["首尔"] = ("首尔", 37.5665, 126.9780),
            ["新加坡"] = ("新加坡", 1.3521, 103.8198),
            ["Beijing"] = ("北京", 39.9042, 116.4074),
            ["Shanghai"] = ("上海", 31.2304, 121.4737),
            ["Shenzhen"] = ("深圳", 22.5431, 114.0579),
            ["Guangzhou"] = ("广州", 23.1291, 113.2644),
            ["Chengdu"] = ("成都", 30.5728, 104.0668),
            ["Hangzhou"] = ("杭州", 30.2741, 120.1551),
            ["Wuhan"] = ("武汉", 30.5928, 114.3055),
            ["Nanjing"] = ("南京", 32.0603, 118.7969),
            ["Chongqing"] = ("重庆", 29.5630, 106.5516),
            ["Xi'an"] = ("西安", 34.3416, 108.9398),
            ["Xian"] = ("西安", 34.3416, 108.9398),
        };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio-DynamicWeather/1.0");
        return client;
    }

    public WeatherSnapshot? LoadCache()
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            return JsonSerializer.Deserialize<WeatherSnapshot>(File.ReadAllText(CachePath));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveCache(WeatherSnapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
        catch
        {
            // 缓存落盘失败不影响界面展示
        }
    }

    /// <summary>拉取最新天气；支持「自动」定位或任意中文/英文城市名。</summary>
    public async Task<WeatherSnapshot> FetchAsync(string cityQuery, Action<string>? log, CancellationToken ct)
    {
        var location = await ResolveLocationAsync(cityQuery, log, ct).ConfigureAwait(false);
        var snapshot = await FetchOpenMeteoAsync(location.Name, location.Lat, location.Lon, ct).ConfigureAwait(false);
        SaveCache(snapshot);
        return snapshot;
    }

    private async Task<(string Name, double Lat, double Lon)> ResolveLocationAsync(
        string cityQuery, Action<string>? log, CancellationToken ct)
    {
        var trimmed = cityQuery.Trim();
        var isAuto = trimmed.Length == 0 ||
                     trimmed.Equals("自动", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase);

        if (!isAuto)
        {
            if (TryMatchChinaCity(trimmed, out var hit))
                return hit;

            var geocoded = await GeocodeCityAsync(trimmed, ct).ConfigureAwait(false);
            if (geocoded is not null)
                return geocoded.Value;

            log?.Invoke($"未找到城市「{trimmed}」，回退到自动定位");
        }

        // 自动 IP 定位：优先国内直连极快节点（纯 UTF-8）
        var uaInfo = await TryUserAgentInfoIpAsync(ct).ConfigureAwait(false);
        if (uaInfo is not null)
        {
            if (TryMatchChinaCity(uaInfo, out var hit))
                return hit;

            var geocoded = await GeocodeCityAsync(uaInfo, ct).ConfigureAwait(false);
            if (geocoded is not null)
                return geocoded.Value;
        }

        var ipip = await TryIpipNetAsync(ct).ConfigureAwait(false);
        if (ipip is not null)
        {
            if (TryMatchChinaCity(ipip, out var hit))
                return hit;

            var geocoded = await GeocodeCityAsync(ipip, ct).ConfigureAwait(false);
            if (geocoded is not null)
                return geocoded.Value;
        }

        var ipWho = await TryIpWhoAsync(ct).ConfigureAwait(false);
        if (ipWho is not null)
            return ipWho.Value;

        // 所有定位节点均超时时，保底返回北京，避免挂件空白
        return ("北京", 39.9042, 116.4074);
    }

    private static bool TryMatchChinaCity(string raw, out (string Name, double Lat, double Lon) result)
    {
        var key = NormalizeCityName(raw);
        if (ChinaCities.TryGetValue(key, out result))
            return true;

        foreach (var pair in ChinaCities)
        {
            if (key.Contains(pair.Key, StringComparison.OrdinalIgnoreCase))
            {
                result = pair.Value;
                return true;
            }
        }

        result = default;
        return false;
    }

    private static string NormalizeCityName(string raw)
    {
        var s = raw.Trim();
        if (s.EndsWith("市", StringComparison.Ordinal) ||
            s.EndsWith("省", StringComparison.Ordinal) ||
            s.EndsWith("区", StringComparison.Ordinal) ||
            s.EndsWith("县", StringComparison.Ordinal))
        {
            if (s.Length > 2)
                s = s[..^1];
        }
        return s;
    }

    private static async Task<string?> TryIpipNetAsync(CancellationToken ct)
    {
        try
        {
            // IPIP.NET 国内节点，纯 UTF-8：{"ret":"ok","data":{"location":["中国","上海","上海","","电信"]}}
            var text = await Http.GetStringAsync("https://myip.ipip.net/json", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("location", out var loc) &&
                loc.ValueKind == JsonValueKind.Array)
            {
                if (loc.GetArrayLength() >= 3)
                {
                    var city = loc[2].GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(city)) return city;
                }
                if (loc.GetArrayLength() >= 2)
                {
                    var pro = loc[1].GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(pro)) return pro;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryUserAgentInfoIpAsync(CancellationToken ct)
    {
        try
        {
            var text = await Http.GetStringAsync("https://ip.useragentinfo.com/json", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var city = root.TryGetProperty("city", out var c) ? c.GetString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(city)) return city;
            var province = root.TryGetProperty("province", out var p) ? p.GetString()?.Trim() : null;
            return string.IsNullOrWhiteSpace(province) ? null : province;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(string Name, double Lat, double Lon)?> TryIpWhoAsync(CancellationToken ct)
    {
        try
        {
            var text = await Http.GetStringAsync("https://ipwho.is/", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("success", out var ok) && !ok.GetBoolean())
                return null;
            var lat = root.GetProperty("latitude").GetDouble();
            var lon = root.GetProperty("longitude").GetDouble();
            var city = root.TryGetProperty("city", out var c) ? c.GetString()?.Trim() : "本地";
            if (!string.IsNullOrWhiteSpace(city) && TryMatchChinaCity(city, out var cn))
                return (cn.Name, lat, lon);
            return (string.IsNullOrWhiteSpace(city) ? "本地" : city, lat, lon);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(string Name, double Lat, double Lon)?> GeocodeCityAsync(string name, CancellationToken ct)
    {
        try
        {
            var encoded = Uri.EscapeDataString(name);
            var url = $"https://geocoding-api.open-meteo.com/v1/search?name={encoded}&count=1&language=zh&format=json";
            var text = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                return null;
            var first = results[0];
            var display = first.TryGetProperty("name", out var n) ? n.GetString() : name;
            var lat = first.GetProperty("latitude").GetDouble();
            var lon = first.GetProperty("longitude").GetDouble();
            return (string.IsNullOrWhiteSpace(display) ? name : display, lat, lon);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<WeatherSnapshot> FetchOpenMeteoAsync(
        string cityName, double lat, double lon, CancellationToken ct)
    {
        var latStr = lat.ToString("F4", CultureInfo.InvariantCulture);
        var lonStr = lon.ToString("F4", CultureInfo.InvariantCulture);

        var weatherUrl =
            $"https://api.open-meteo.com/v1/forecast?latitude={latStr}&longitude={lonStr}" +
            "&current=temperature_2m,relative_humidity_2m,apparent_temperature,is_day,weather_code,wind_speed_10m,wind_direction_10m" +
            "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max" +
            "&forecast_days=5&timezone=auto";

        var aqiUrl =
            $"https://air-quality-api.open-meteo.com/v1/air-quality?latitude={latStr}&longitude={lonStr}" +
            "&current=us_aqi&timezone=auto";

        var weatherTask = Http.GetStringAsync(weatherUrl, ct);
        var aqiTask = TryFetchAqiAsync(aqiUrl, ct);

        var weatherJson = await weatherTask.ConfigureAwait(false);
        var aqi = await aqiTask.ConfigureAwait(false);

        using var doc = JsonDocument.Parse(weatherJson);
        var root = doc.RootElement;
        var current = root.GetProperty("current");

        var temp = current.GetProperty("temperature_2m").GetDouble();
        var apparent = current.GetProperty("apparent_temperature").GetDouble();
        var humidity = (int)Math.Round(current.GetProperty("relative_humidity_2m").GetDouble());
        var isDay = current.GetProperty("is_day").GetInt32() == 1;
        var code = current.GetProperty("weather_code").GetInt32();
        var windSpeed = current.GetProperty("wind_speed_10m").GetDouble();
        var windDirDeg = current.GetProperty("wind_direction_10m").GetDouble();

        var (kind, conditionText) = MapWmoCode(code);

        var dailyList = new List<DailyForecastItem>();
        var todayMax = (int)Math.Round(temp + 2);
        var todayMin = (int)Math.Round(temp - 2);
        var todayPrecip = 0;

        if (root.TryGetProperty("daily", out var daily))
        {
            var times = daily.GetProperty("time");
            var codes = daily.GetProperty("weather_code");
            var maxs = daily.GetProperty("temperature_2m_max");
            var mins = daily.GetProperty("temperature_2m_min");
            var precips = daily.TryGetProperty("precipitation_probability_max", out var p) ? p : default;

            var count = times.GetArrayLength();
            for (var i = 0; i < count; i++)
            {
                var dMax = (int)Math.Round(maxs[i].GetDouble());
                var dMin = (int)Math.Round(mins[i].GetDouble());
                var dCode = codes[i].GetInt32();
                var dPrecip = precips.ValueKind == JsonValueKind.Array && i < precips.GetArrayLength() &&
                              precips[i].ValueKind == JsonValueKind.Number
                    ? precips[i].GetInt32()
                    : 0;

                if (i == 0)
                {
                    todayMax = dMax;
                    todayMin = dMin;
                    todayPrecip = dPrecip;
                    continue;
                }

                var dateStr = times[i].GetString() ?? "";
                var dayLabel = FormatDayLabel(dateStr, i);
                var (dKind, dText) = MapWmoCode(dCode);
                dailyList.Add(new DailyForecastItem(dayLabel, dKind, dText, dMax, dMin, dPrecip));
            }
        }

        return new WeatherSnapshot(
            CityName: cityName,
            Latitude: lat,
            Longitude: lon,
            Temperature: temp,
            ApparentTemperature: apparent,
            Humidity: humidity,
            WindSpeedKmh: windSpeed,
            WindDirection: FormatWindDirection(windDirDeg),
            WeatherCode: code,
            Kind: kind,
            ConditionText: conditionText,
            IsDay: isDay,
            TodayMax: todayMax,
            TodayMin: todayMin,
            PrecipChance: todayPrecip,
            Aqi: aqi,
            AqiLabel: FormatAqiLabel(aqi),
            Daily: dailyList,
            UpdatedAt: DateTime.Now);
    }

    private static async Task<int?> TryFetchAqiAsync(string url, CancellationToken ct)
    {
        try
        {
            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("current", out var cur) &&
                cur.TryGetProperty("us_aqi", out var val) &&
                val.ValueKind == JsonValueKind.Number)
            {
                return (int)Math.Round(val.GetDouble());
            }
        }
        catch
        {
            // AQI 是增强项，失败不影响主天气
        }
        return null;
    }

    private static string FormatDayLabel(string isoDate, int offset)
    {
        if (offset == 1) return "明天";
        if (DateTime.TryParseExact(isoDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return dt.DayOfWeek switch
            {
                DayOfWeek.Monday => "周一",
                DayOfWeek.Tuesday => "周二",
                DayOfWeek.Wednesday => "周三",
                DayOfWeek.Thursday => "周四",
                DayOfWeek.Friday => "周五",
                DayOfWeek.Saturday => "周六",
                DayOfWeek.Sunday => "周日",
                _ => isoDate[5..]
            };
        }
        return offset == 2 ? "后天" : $"+{offset}天";
    }

    private static string FormatWindDirection(double degrees)
    {
        var dirs = new[] { "北风", "东北风", "东风", "东南风", "南风", "西南风", "西风", "西北风" };
        var idx = (int)Math.Round(((degrees % 360) + 360) % 360 / 45.0) % 8;
        return dirs[idx];
    }

    private static string FormatAqiLabel(int? aqi) => aqi switch
    {
        null => "",
        <= 50 => "优",
        <= 100 => "良",
        <= 150 => "轻度",
        <= 200 => "中度",
        <= 300 => "重度",
        _ => "严重"
    };

    public static (WeatherKind Kind, string Text) MapWmoCode(int code) => code switch
    {
        0 => (WeatherKind.Clear, "晴"),
        1 => (WeatherKind.PartlyCloudy, "晴间多云"),
        2 => (WeatherKind.PartlyCloudy, "多云"),
        3 => (WeatherKind.Cloudy, "阴"),
        45 or 48 => (WeatherKind.Fog, "雾"),
        51 or 53 => (WeatherKind.LightRain, "毛毛雨"),
        55 => (WeatherKind.LightRain, "细雨"),
        56 or 57 => (WeatherKind.Sleet, "冻雨"),
        61 => (WeatherKind.LightRain, "小雨"),
        63 => (WeatherKind.LightRain, "中雨"),
        65 => (WeatherKind.HeavyRain, "大雨"),
        66 or 67 => (WeatherKind.Sleet, "冻雨"),
        71 => (WeatherKind.Snow, "小雪"),
        73 => (WeatherKind.Snow, "中雪"),
        75 => (WeatherKind.Snow, "大雪"),
        77 => (WeatherKind.Snow, "雪粒"),
        80 => (WeatherKind.LightRain, "阵雨"),
        81 => (WeatherKind.HeavyRain, "中阵雨"),
        82 => (WeatherKind.HeavyRain, "暴雨"),
        85 or 86 => (WeatherKind.Snow, "阵雪"),
        95 => (WeatherKind.Thunderstorm, "雷阵雨"),
        96 or 99 => (WeatherKind.Thunderstorm, "雷阵雨伴冰雹"),
        _ => (WeatherKind.PartlyCloudy, "多云")
    };
}
