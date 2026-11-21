(function () {
  'use strict';
  // AniSkip: метки пропуска заставок для онлайн-источников, отдельный плагин (без правки Online/plugin.js)
  if (window.aniskip_plugin || !window.Lampa || !Lampa.Player) return;
  window.aniskip_plugin = true;

  var HOST = '{localhost}/';
  var cache = {};
  var pending = false;

  function account(url) {
    var email = Lampa.Storage.get('account_email');
    if (email) url += '&account_email=' + encodeURIComponent(email);
    var uid = Lampa.Storage.get('lampac_unic_id', '');
    if (uid) url += '&uid=' + encodeURIComponent(uid);
    return url;
  }

  // не даём провайдеру затереть метки пустым значением; его непустые метки приоритетнее
  function hold(item, json) {
    var cur = json;
    try {
      Object.defineProperty(item, 'segments', {
        configurable: true,
        enumerable: true,
        get: function () { return cur; },
        set: function (v) { if (v && ((v.skip && v.skip.length) || (v.ad && v.ad.length))) cur = v; }
      });
    } catch (e) {
      item.segments = json;
    }
  }

  function load(item, done) {
    var a = Lampa.Activity.active();
    var m = (a && a.movie) || {};
    if (!item || typeof item !== 'object' || item.segments || !item.season || !item.episode) return done();
    // аниме: жанр «Анимация», страна JP/CN/KR; остальные сериалы идут через TheIntroDB по tmdb_id
    var anime = (m.genres || []).some(function (g) { return g.id == 16; }) && (m.origin_country || []).some(function (c) { return ['JP', 'CN', 'KR'].indexOf(c) !== -1; });
    var tmdb = m.tmdb_id || ((m.source || 'tmdb') == 'tmdb' ? m.id : 0);
    var year = (m.first_air_date || '').slice(0, 4);
    if (anime && item.season > 1) {
      // сезон 2+: отдельная запись MAL, сервер выбирает её по году выхода сезона
      var sn = (m.seasons || []).filter(function (s) { return s.season_number == item.season; })[0];
      if (sn && sn.air_date) year = sn.air_date.slice(0, 4);
      else anime = false;
    }
    if (!anime && !tmdb) return done();

    var url = HOST + 'aniskip?e=' + item.episode + '&s=' + item.season + (tmdb ? '&tmdb_id=' + tmdb : '') + (anime ? '&year=' + (year || 0) + '&title=' + encodeURIComponent(m.name || m.title || '') : '');
    if (cache[url] !== undefined) {
      if (cache[url]) hold(item, cache[url]);
      return done();
    }
    var net = new Lampa.Reguest();
    net.timeout(4000);
    net.silent(account(url), function (json) {
      var ok = json && json.skip && json.skip.length;
      cache[url] = ok ? json : null;
      if (ok) hold(item, json);
      done();
    }, function () { done(); });
  }

  var play = Lampa.Player.play;
  var playlist = Lampa.Player.playlist;

  Lampa.Player.play = function (el) {
    var self = this, args = arguments;
    pending = !!(el && el.isonline);
    if (!pending) return play.apply(self, args);
    load(el, function () { play.apply(self, args); });
  };

  Lampa.Player.playlist = function (list) {
    var ret = playlist.apply(this, arguments);
    if (pending && list && list.length > 1) {
      pending = false;
      var i = 0;
      (function next() {
        while (i < list.length && !(list[i] && list[i].season && list[i].episode && !list[i].segments)) i++;
        if (i >= list.length) return;
        load(list[i++], next);
      })();
    }
    return ret;
  };
})();
