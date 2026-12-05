using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using Shared.Attributes;
using Shared.Models.Templates;
using Shared.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Web;

namespace AniSkip;

public class AniSkipController : BaseController
{
    // ponytail: без лимита размера и без TTL, достаточно для личного сервера; ограничить, если вырастет
    static readonly ConcurrentDictionary<string, int> malCache = new();

    sealed record Mark(string Type, double Start, double End, double Len);

    /// <summary>Клиентский плагин Lampa: подключается через LampaWeb.customPlugins, правка Online/plugin.js не нужна.</summary>
    [HttpGet, AllowAnonymous]
    [Route("aniskip.js")]
    public ActionResult Plugin()
    {
        string file = $"{ModInit.modpath}/client/aniskip.js";
        if (!System.IO.File.Exists(file))
            return NotFound();

        return Content(System.IO.File.ReadAllText(file).Replace("{localhost}", host), "application/javascript; charset=utf-8");
    }

    /// <summary>
    /// Метки пропуска в формате SegmentTpl ({"ad":[],"skip":[{"start","end"}]}).
    /// Аниме (title + year или mal_id): AniSkip, MAL ID через Shikimori (id Shikimori == MAL id).
    /// Любой сериал (tmdb_id + s): TheIntroDB; для аниме это запасной источник, если AniSkip пуст.
    /// Сбой источника без найденных меток отдаёт 503 (не кэшируется), «меток нет» отдаёт {} (кэшируется).
    /// </summary>
    [HttpGet]
    [Staticache(cacheMinutes: 720, always: true, queryKeys: new[] { "title", "year", "e", "mal_id", "tmdb_id", "s" })]
    [Route("aniskip")]
    async public Task<ActionResult> Index(string title, int year, int e, int mal_id, int tmdb_id, int s)
    {
        bool anime = mal_id > 0 || !string.IsNullOrWhiteSpace(title);

        if (e <= 0 || (!anime && (tmdb_id <= 0 || s <= 0)))
            return BadRequest();

        var segments = new SegmentTpl();
        bool failed = false;
        double ripLength = 0;

        if (anime)
        {
            var ani = await FromAniSkip(segments, title, year, e, mal_id);
            if (!ani.ok)
                failed = true;

            ripLength = ani.length;
        }

        if (segments.IsEmpty && tmdb_id > 0 && s > 0 && !await FromIntroDb(segments, tmdb_id, s, e))
            failed = true;

        if (segments.IsEmpty && failed)
            return StatusCode(503);

        var body = new Dictionary<string, object>();

        var obj = segments.ToObject();
        if (obj != null)
        {
            foreach (var kv in obj)
                body[kv.Key] = kv.Value;

            // эталонная длина рипа (мс): плеер Lampa по ней подгоняет метки под реальную длину файла (Segments.adjust на loadeddata)
            if (ripLength > 0)
                body["duration_ms"] = (long)Math.Round(ripLength * 1000);
        }

        return ContentTo(JsonConvert.SerializeObject(body), "application/json; charset=utf-8");
    }

    #region FromAniSkip
    // false: сбой сети/разбора; true: ответ получен (меток может не быть)
    // length: длина рипа (с), к которому приведены метки; 0 — неизвестна
    async Task<(bool ok, double length)> FromAniSkip(SegmentTpl segments, string title, int year, int e, int mal_id)
    {
        int mal = mal_id;

        if (mal <= 0)
        {
            string key = $"{title}:{year}";

            if (!malCache.TryGetValue(key, out mal))
            {
                string shiki = await Http.Get($"https://shikimori.io/api/animes?limit=5&search={HttpUtility.UrlEncode(title)}", timeoutSeconds: 8);
                if (shiki == null)
                    return (false, 0);

                try
                {
                    // только tv; при известном годе требуем совпадение года выхода
                    var anime = JArray.Parse(shiki).FirstOrDefault(a =>
                        (string)a["kind"] == "tv" &&
                        (year == 0 || ((string)a["aired_on"])?.StartsWith(year.ToString()) == true));

                    mal = anime == null ? 0 : (int)anime["id"];
                }
                catch (Exception)
                {
                    return (false, 0);
                }

                if (mal > 0)
                    malCache[key] = mal;
            }
        }

        if (mal <= 0)
            return (true, 0);

        // statusCodeOK: false, потому что «меток нет» AniSkip отдаёт как 404 с телом
        string json = await Http.Get($"https://api.aniskip.com/v2/skip-times/{mal}/{e}?types=op&types=ed&types=recap&episodeLength=0", timeoutSeconds: 8, statusCodeOK: false);
        if (json == null)
            return (false, 0);

        double rip = 0;

        try
        {
            var results = JObject.Parse(json)["results"] as JArray;

            var items = (results ?? new JArray())
                .Select(i => new Mark((string)i["skipType"], (double)i["interval"]["startTime"], (double)i["interval"]["endTime"], i["episodeLength"]?.Value<double?>() ?? 0))
                .ToList();

            // episodeLength=0 возвращает метки от разных рипов. Берём рип, где есть и заставка, и титры (метки согласованы),
            // иначе рип заставки, иначе любой с известной длиной
            rip = items.Where(i => i.Type == "op" && i.Len > 0 && items.Any(x => x.Type == "ed" && Math.Abs(x.Len - i.Len) < 1)).Select(i => i.Len).FirstOrDefault();
            if (rip == 0)
                rip = items.Where(i => i.Type == "op" && i.Len > 0).Select(i => i.Len).FirstOrDefault();
            if (rip == 0)
                rip = items.Where(i => i.Len > 0).Select(i => i.Len).FirstOrDefault();

            foreach (string type in new[] { "op", "ed", "recap" })
            {
                var r = items
                    .Where(i => i.Type == type)
                    .OrderBy(i => rip > 0 && Math.Abs(i.Len - rip) < 1 ? 0 : 1)
                    .FirstOrDefault();

                if (r == null)
                    continue;

                double start = r.Start, end = r.End;

                // метка из другого рипа: титры привязаны к концу файла, переносим их в рип заставки
                if (type == "ed" && rip > 0 && r.Len > 0 && Math.Abs(r.Len - rip) >= 1)
                {
                    start = rip - (r.Len - r.Start);
                    end = rip - (r.Len - r.End);
                }

                int startSec = Math.Max(0, (int)start);
                int endSec = (int)Math.Ceiling(end);

                // отбрасываем пустые и перевёрнутые интервалы (например 0–0)
                if (endSec > startSec)
                    segments.skip(startSec, endSec);
            }
        }
        catch (Exception)
        {
            return (false, 0);
        }

        return (true, segments.IsEmpty ? 0 : rip);
    }
    #endregion

    #region FromIntroDb
    // false: сбой сети/разбора/неожиданный ответ; true: ответ получен (меток может не быть)
    async Task<bool> FromIntroDb(SegmentTpl segments, int tmdb_id, int s, int e)
    {
        string json = await Http.Get($"https://api.theintrodb.org/v4/media?tmdb_id={tmdb_id}&season={s}&episode={e}", timeoutSeconds: 8, statusCodeOK: false);
        if (json == null)
            return false;

        try
        {
            var root = JObject.Parse(json);

            // у успешного ответа всегда есть type; иначе это ошибка (лимит, не найдено и т.п.), её не кэшируем
            if (root["type"] == null)
                return false;

            foreach (string type in new[] { "intro", "recap", "credits" })
            {
                if (root[type] is not JArray arr)
                    continue;

                foreach (var it in arr)
                {
                    long start = it.Value<long?>("start_ms") ?? 0;
                    long? end = it.Value<long?>("end_ms");

                    // ponytail: end_ms = null (титры до конца серии) -> 86400 с; проверить, как плеер Lampa пропускает за пределы длины
                    int startSec = (int)(start / 1000);
                    int endSec = end.HasValue ? (int)Math.Ceiling(end.Value / 1000.0) : 86400;

                    if (endSec > startSec)
                        segments.skip(startSec, endSec);
                }
            }
        }
        catch (Exception)
        {
            return false;
        }

        return true;
    }
    #endregion
}
