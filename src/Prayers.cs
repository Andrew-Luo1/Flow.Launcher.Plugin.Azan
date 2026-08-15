using System.Collections.Generic;
using System.Linq;
using System;
using Flow.Launcher.Plugin;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using System.Net.Http;
using System.IO;
using System.Globalization;
using System.Text;

namespace Flow.Launcher.Plugin.Azan
{
    class Prayers
    {
        private static readonly CultureInfo EnUs = CultureInfo.GetCultureInfo("en-US");
        private const string AladhanCalendarUrl = "http://api.aladhan.com/v1/calendar";
        private const int CurrentPrayerScore = 10000000;

        public JToken TimingsResponse;

        private readonly PluginInitContext _context;
        private readonly Settings _settings;

        public Dictionary<string, List<string>> PrayerTimesSorted => GetPrayTime(sort: true);

        public Dictionary<string, List<string>> PrayerTimes => GetPrayTime(sort: false);

        public string HijriDate { get; set; } = string.Empty;

        private string TimingsCachePath =>
            Path.Combine(_context.CurrentPluginMetadata.PluginDirectory, "Timings.json");

        internal Prayers(PluginInitContext context, Settings settings)
        {
            CultureInfo.DefaultThreadCurrentCulture = EnUs;
            CultureInfo.DefaultThreadCurrentUICulture = EnUs;
            _context = context;
            _settings = settings;
            GetTimingsFromJson();
        }

        Dictionary<string, List<string>> GetPrayTime(bool sort = true)
        {
            var prayerTimes = new Dictionary<string, List<string>>();
            if (TimingsResponse == null)
                return prayerTimes;

            var today = DateTime.Now.ToString("dd-MM-yyyy", EnUs);
            foreach (var day in GetMonthTimings())
            {
                if (day["date"]["gregorian"]["date"].ToString() != today)
                    continue;

                foreach (var pray in day["timings"].ToObject<Dictionary<string, string>>())
                {
                    if (!_settings.Timings.Contains(pray.Key))
                        continue;

                    string name = GetDisplayName(day, pray.Key);
                    prayerTimes[name] = BuildPrayerEntry(name, pray.Value);
                }

                HijriDate =
                    $"{day["date"]["hijri"]["day"]} {day["date"]["hijri"]["month"]["en"]} {day["date"]["hijri"]["year"]}";

                if (!sort)
                    return prayerTimes;
            }

            if (!sort)
                return prayerTimes;

            return prayerTimes
                .OrderByDescending(prayer => int.Parse(prayer.Value[1]))
                .ToDictionary(prayer => prayer.Key, prayer => prayer.Value);
        }

        JToken GetMonthTimings()
        {
            try
            {
                if (_settings.Sync != "Monthly")
                    return TimingsResponse[DateTime.Now.Month.ToString(EnUs)];

                // Touch first element so invalid/empty payloads fall into the catch below.
                _ = TimingsResponse.First()["date"]["gregorian"]["date"];
                return TimingsResponse;
            }
            catch
            {
                return JToken.FromObject(new object());
            }
        }

        static string GetDisplayName(JToken day, string prayerKey)
        {
            bool isFriday = day["date"]["gregorian"]["weekday"]["en"].ToString() == "Friday";
            return isFriday && prayerKey == "Dhuhr" ? "Al Juma'a" : prayerKey;
        }

        List<string> BuildPrayerEntry(string name, string rawTiming)
        {
            string prayTimeString = StripTimezoneSuffix(rawTiming);
            string displayTime = _settings.Timeformat24
                ? prayTimeString
                : DateTime.ParseExact(prayTimeString, "HH:mm", null).ToString("hh:mm tt", EnUs);

            var dateTime = DateTime.Parse(DateTime.Now.ToShortDateString() + " " + prayTimeString);
            TimeSpan timeDifference = dateTime - DateTime.Now;
            int score = ScoreFromTimeDifference(timeDifference);
            string countdown = timeDifference.ToString().Split(".")[0].Replace("-", "+ ");

            if (score < 0)
            {
                int durationMinutes = Convert.ToInt32(_settings.Duration);
                bool pastDisplayWindow =
                    Math.Abs(score) > (1000000 / durationMinutes) && name != "Imsak";

                if (pastDisplayWindow)
                    score = CurrentPrayerScore;
                else
                    countdown = (dateTime - DateTime.Now.AddDays(-1)).ToString().Split(".")[0];
            }

            return new List<string>
            {
                displayTime,
                score.ToString(),
                countdown
            };
        }

        static string StripTimezoneSuffix(string rawTiming) =>
            rawTiming.Split("(")[0].Trim();

        static int ScoreFromTimeDifference(TimeSpan timeDifference)
        {
            try
            {
                return 1000000 / (int)timeDifference.TotalMinutes;
            }
            catch (DivideByZeroException)
            {
                return CurrentPrayerScore;
            }
        }

        public void GetTimingsFromJson(bool force = false)
        {
            if (_settings.SyncAutomatically || force)
            {
                if (TryLoadFromApi(out var data))
                {
                    TimingsResponse = data;
                    SaveTimingsCache(data);
                }
                else
                {
                    TimingsResponse = LoadTimingsCache();
                }
                return;
            }

            string jsonString = File.ReadAllText(TimingsCachePath);
            if (string.IsNullOrEmpty(jsonString))
            {
                if (TryLoadFromApi(out var data) && data.Count() != 0)
                {
                    TimingsResponse = data;
                    SaveTimingsCache(data);
                    return;
                }
            }

            TimingsResponse = JsonConvert.DeserializeObject<JToken>(jsonString);
        }

        bool TryLoadFromApi(out JToken data)
        {
            JObject response = FireAPIRequest();
            if (response.ContainsKey("data"))
            {
                data = response["data"];
                return true;
            }

            data = null;
            return false;
        }

        void SaveTimingsCache(JToken data) =>
            File.WriteAllText(TimingsCachePath, JsonConvert.SerializeObject(data));

        JToken LoadTimingsCache()
        {
            string jsonString = File.ReadAllText(TimingsCachePath);
            return JsonConvert.DeserializeObject<JToken>(jsonString);
        }

        public string ParseUrlTimingsForMonth()
        {
            var url = new StringBuilder(AladhanCalendarUrl);

            if (_settings.Sync == "Monthly")
                url.Append($"/{DateTime.Now.Year}/{DateTime.Now.Month}");
            else
                url.Append($"/{DateTime.Now.Year}");

            url.Append($"?latitude={_settings.Latitude}&longitude={_settings.Longitude}");
            AppendQueryIfPresent(url, "method", _settings.Method);
            AppendQueryIfPresent(url, "tune", _settings.Tune);
            AppendQueryIfPresent(url, "adjustment", _settings.Adjustment);
            return url.ToString();
        }

        static void AppendQueryIfPresent(StringBuilder url, string name, string value)
        {
            if (!string.IsNullOrEmpty(value))
                url.Append($"&{name}={value}");
        }

        JObject FireAPIRequest()
        {
            string requestUrl = ParseUrlTimingsForMonth();
            using (HttpClient client = new HttpClient())
            {
                try
                {
                    HttpResponseMessage response = client.GetAsync(requestUrl).Result;
                    if (response.IsSuccessStatusCode)
                    {
                        string responseBody = response.Content.ReadAsStringAsync().Result;
                        return JObject.Parse(responseBody);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Exception: {ex.Message}");
                }
            }
            return new JObject();
        }
    }
}
