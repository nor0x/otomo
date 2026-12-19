/*
 * Realm map: the script block of the built-in Realm design (otomo/otomo, spec 26 §6.2). MIT licensed.
 *
 * An isometric island drawn on a canvas, with every agent as a hero. Where a hero goes says what its agent does:
 *   forge             running                         library      running, with a knowledge base
 *   artificers' hall  running, with a computer        rookery      running and delegating (ravens fly to the delegate)
 *   guild hall        waiting for you (quest board)   shrine       failed
 *   inn               disabled (asleep on the bench)  campfire …   idle: rests, fishes, browses the market, roams
 * The buildings show the rest of the workspace: tomes per knowledge base, a scrying mirror per agent computer, notes on
 * the quest board per inbox item, the clock tower's hands and its bell before a job runs, coins in the treasury for
 * today's spend. The sky follows the clock (option `sky`). Hover shows details; a click navigates through the host.
 * With reduced motion or while hidden nothing moves.
 */
(function () {
  'use strict';

  var canvas = document.getElementById('world');
  var ctx = canvas.getContext('2d');
  var tip = document.getElementById('tip');

  // ---------- geometry ----------
  var N = 16;
  var HW = 32;
  var HH = 16;
  function P(gx, gy, z) {
    return [(gx - gy) * HW, (gx + gy) * HH - (z || 0)];
  }
  // The world box the camera fits: the island, the tallest towers and the top of the island's underside.
  var BOX = { x0: -545, x1: 545, y0: -168, y1: 600 };

  // ---------- small helpers ----------
  function hash(text) {
    var h = 2166136261;
    for (var i = 0; i < text.length; i++) {
      h ^= text.charCodeAt(i);
      h = Math.imul(h, 16777619);
    }
    return h >>> 0;
  }
  function rng(seed) {
    var a = seed >>> 0;
    return function () {
      a = (a + 0x6d2b79f5) >>> 0;
      var t = a;
      t = Math.imul(t ^ (t >>> 15), t | 1);
      t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
      return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
  }
  function hex(c) {
    if (c.charAt(0) !== '#') return c.replace(/[^\d,.]/g, '').split(',').map(Number);
    var n = parseInt(c.slice(1), 16);
    return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
  }
  function rgb(a) {
    return 'rgb(' + Math.round(a[0]) + ',' + Math.round(a[1]) + ',' + Math.round(a[2]) + ')';
  }
  function mix(a, b, t) {
    var x = hex(a);
    var y = hex(b);
    return rgb([x[0] + (y[0] - x[0]) * t, x[1] + (y[1] - x[1]) * t, x[2] + (y[2] - x[2]) * t]);
  }
  function shade(c, amount) {
    return amount >= 0 ? mix(c, '#ffffff', amount) : mix(c, '#000000', -amount);
  }
  function poly(points, fill, stroke, width) {
    ctx.beginPath();
    for (var i = 0; i < points.length; i++) {
      if (i) ctx.lineTo(points[i][0], points[i][1]);
      else ctx.moveTo(points[i][0], points[i][1]);
    }
    ctx.closePath();
    if (fill) {
      ctx.fillStyle = fill;
      ctx.fill();
    }
    if (stroke) {
      ctx.strokeStyle = stroke;
      ctx.lineWidth = width || 1;
      ctx.stroke();
    }
  }
  function ellipse(x, y, rx, ry, fill, stroke, width) {
    ctx.beginPath();
    ctx.ellipse(x, y, Math.max(0.1, rx), Math.max(0.1, ry), 0, 0, Math.PI * 2);
    if (fill) {
      ctx.fillStyle = fill;
      ctx.fill();
    }
    if (stroke) {
      ctx.strokeStyle = stroke;
      ctx.lineWidth = width || 1;
      ctx.stroke();
    }
  }
  function line(x0, y0, x1, y1, color, width) {
    ctx.beginPath();
    ctx.moveTo(x0, y0);
    ctx.lineTo(x1, y1);
    ctx.strokeStyle = color;
    ctx.lineWidth = width || 1;
    ctx.stroke();
  }
  // Draws in the plane of a wall: 'L' faces down-left (+gy), 'R' faces down-right (+gx). Local x runs along the wall
  // (32 units per tile), local y downwards in pixels; (0, 0) is the given point.
  function onFace(face, gx, gy, z, draw) {
    var p = P(gx, gy, z);
    ctx.save();
    ctx.translate(p[0], p[1]);
    ctx.transform(1, face === 'L' ? 0.5 : -0.5, 0, 1, 0, 0);
    draw();
    ctx.restore();
  }
  function shortText(text, max) {
    text = String(text || '').replace(/\s+/g, ' ').trim();
    return text.length > max ? text.slice(0, max - 1) + '…' : text;
  }
  function esc(text) {
    return String(text).replace(/[&<>"]/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c];
    });
  }

  // ---------- the island ----------
  var LAKE = { x: 1.6, y: 13.2, rx: 1.9, ry: 3.0 };
  var FIRE = [8.0, 7.4];
  function inLake(gx, gy) {
    var dx = (gx - LAKE.x) / LAKE.rx;
    var dy = (gy - LAKE.y) / LAKE.ry;
    return dx * dx + dy * dy < 1;
  }
  function inPlaza(gx, gy) {
    var dx = gx - FIRE[0];
    var dy = gy - FIRE[1];
    return dx * dx + dy * dy < 4.2;
  }
  function inField(tx, ty) {
    return tx >= 14 && ty >= 13;
  }
  // Road tiles: the east-west road on row 9 and the lanes to each place.
  var ROADS = {};
  function road(x0, y0, x1, y1) {
    for (var x = Math.min(x0, x1); x <= Math.max(x0, x1); x++)
      for (var y = Math.min(y0, y1); y <= Math.max(y0, y1); y++) ROADS[x + ',' + y] = true;
  }
  road(2, 9, 13, 9);
  road(3, 6, 3, 9);
  road(5, 3, 5, 11);
  road(9, 3, 9, 9);
  road(11, 9, 11, 14);
  road(12, 3, 12, 9);
  road(13, 4, 13, 9);
  road(10, 7, 10, 14);
  road(8, 14, 10, 14);
  road(2, 8, 2, 10);
  road(11, 12, 12, 12);
  road(11, 14, 13, 14);

  // Where a hero walks: from the road (y 9.5) along the lane to its spots.
  var LANE = 9.5;
  function seats() {
    var out = [];
    for (var i = 0; i < 8; i++) {
      var a = Math.PI * 0.2 + (i * Math.PI * 2) / 8;
      out.push([FIRE[0] + Math.cos(a) * 1.25, FIRE[1] + Math.sin(a) * 1.25]);
    }
    return out;
  }
  var PLACES = {
    fire: { route: [[8.0, LANE]], spots: seats() },
    library: { route: [[3.5, LANE], [3.5, 6.4]], spots: [[3.5, 5.95], [3.0, 6.25], [4.0, 6.15], [2.7, 6.65], [4.3, 6.55], [3.5, 6.7]] },
    clock: { route: [[5.5, LANE], [5.5, 3.4]], spots: [[5.5, 3.0], [5.05, 3.3], [5.95, 3.3], [5.5, 3.65]] },
    hall: { route: [[9.5, LANE], [9.5, 3.9]], spots: [[8.3, 3.55], [9.0, 3.55], [9.7, 3.55], [10.4, 3.55], [9.4, 4.2]] },
    rookery: { route: [[13.5, LANE], [13.5, 4.9]], spots: [[14.55, 4.25], [15.2, 4.45], [14.1, 4.65], [15.55, 4.9]] },
    guild: { route: [[12.5, LANE], [12.5, 4.4]], spots: [[12.5, 3.7], [11.95, 3.95], [13.05, 3.9], [12.25, 4.45], [12.8, 4.5], [11.7, 4.6]] },
    forge: { route: [[11.5, LANE], [11.5, 12.8]], spots: [[12.25, 12.8], [11.85, 13.25], [12.65, 13.35], [11.6, 13.7]] },
    inn: { route: [[10.5, LANE], [10.5, 14.45]], spots: [[7.45, 14.45], [7.95, 14.45], [8.45, 14.45], [6.95, 14.45]] },
    treasury: { route: [[2.5, LANE], [2.5, 8.8]], spots: [[2.35, 8.55], [1.6, 9.3]] },
    shrine: { route: [[5.5, LANE], [5.5, 11.4], [4.9, 11.9]], spots: [[4.65, 12.45], [5.25, 13.35], [4.05, 12.75], [4.55, 14.45]] },
    dock: { route: [[2.5, LANE], [2.5, 9.95]], spots: [[2.3, 10.2]] },
    market: { route: [[10.5, LANE], [10.5, 8.0]], spots: [[10.45, 7.85], [11.05, 8.05]] },
    fields: { route: [[11.5, LANE], [11.5, 14.5], [13.6, 14.5]], spots: [[13.9, 14.5], [14.6, 15.1], [14.3, 13.75]] }
  };
  var MIRRORS = [[8.3, 2.95], [9.0, 2.95], [9.7, 2.95], [10.4, 2.95]];

  // Trees and small things, placed once with a fixed seed on free grass.
  var BLOCKED = [
    [1.8, 3.0, 4.4, 5.4], [4.6, 0.9, 6.4, 3.2], [7.5, 0.3, 10.9, 3.4], [11.0, 0.2, 14.2, 3.0],
    [11.4, 2.8, 13.6, 5.0], [13.8, 2.2, 15.9, 5.4], [12.3, 9.9, 15.0, 13.8], [5.6, 11.4, 9.6, 16.0],
    [0.5, 5.9, 3.6, 8.9], [3.4, 11.6, 6.0, 15.2], [9.9, 6.2, 11.8, 8.2], [5.9, 5.3, 7.4, 6.8]
  ];
  function free(gx, gy) {
    var tx = Math.floor(gx);
    var ty = Math.floor(gy);
    if (ROADS[tx + ',' + ty] || inLake(gx, gy) || inLake(gx + 0.6, gy + 0.6) || inPlaza(gx, gy) || inField(tx, ty)) return false;
    for (var i = 0; i < BLOCKED.length; i++) {
      var b = BLOCKED[i];
      if (gx > b[0] && gx < b[2] && gy > b[1] && gy < b[3]) return false;
    }
    return gx > 0.35 && gy > 0.35 && gx < N - 0.35 && gy < N - 0.35;
  }
  var TREES = [];
  var DECOR = [];
  (function plant() {
    var r = rng(7);
    for (var i = 0; i < 900 && TREES.length < 70; i++) {
      var gx = r() * N;
      var gy = r() * N;
      var edge = Math.min(gx, gy, N - gx, N - gy);
      var wanted = edge < 1.6 ? 0.8 : edge < 3 ? 0.18 : 0.03;
      // Keep the view of the village open in front: fewer trees near the front edges.
      if (gx + gy > 23 && edge > 0.9) wanted *= 0.25;
      if (r() > wanted || !free(gx, gy)) continue;
      var close = false;
      for (var j = 0; j < TREES.length; j++) {
        var t = TREES[j];
        if (Math.abs(t.x - gx) + Math.abs(t.y - gy) < 0.85) close = true;
      }
      if (!close) TREES.push({ x: gx, y: gy, kind: r() < 0.55 ? 'pine' : 'oak', size: 0.8 + r() * 0.45, tint: r() });
    }
    for (var k = 0; k < 120; k++) {
      var dx = r() * N;
      var dy = r() * N;
      if (free(dx, dy)) DECOR.push({ x: dx, y: dy, kind: r() < 0.45 ? 'flowers' : r() < 0.6 ? 'bush' : 'rock', tint: r() });
    }
  })();

  // ---------- state ----------
  var data = { agents: [], inbox: { count: 0, items: [] }, delegations: [], jobs: { upcoming: [] }, knowledge: { bases: [] }, usage: null };
  var options = { sky: 'auto', names: true };
  var still = false;
  var visible = true;
  var heroes = new Map();
  var hits = [];
  var hover = null;
  var pointer = null;
  var view = { scale: 1, ox: 0, oy: 0, w: 0, h: 0, dpr: 1 };
  var terrain = null;
  var clock = 0;
  var lastFrame = 0;
  var nextChatter = 4;
  var locale = 'en';

  var STATUS = {
    Running: { label: 'Working', color: '#6fb6ff' },
    WaitingForInput: { label: 'Waiting for you', color: '#f2c14e' },
    Error: { label: 'Something went wrong', color: '#ff5a5f' },
    Disabled: { label: 'Disabled', color: '#9b9b9b' },
    Idle: { label: 'Idle', color: '#7cc46b' }
  };
  function statusOf(agent) {
    return STATUS[agent.status] ? agent.status : 'Idle';
  }

  // ---------- heroes ----------
  var CLASSES = [
    { name: 'Wizard', hat: 'wizard', tool: 'staff' },
    { name: 'Knight', hat: 'helm', tool: 'sword' },
    { name: 'Ranger', hat: 'hood', tool: 'bow' },
    { name: 'Cleric', hat: 'circlet', tool: 'mace' },
    { name: 'Bard', hat: 'cap', tool: 'lute' },
    { name: 'Druid', hat: 'antlers', tool: 'staff' },
    { name: 'Artificer', hat: 'goggles', tool: 'wrench' },
    { name: 'Rogue', hat: 'hood', tool: 'dagger' }
  ];
  var CLOAKS = ['#8e2a3a', '#2f5d8a', '#3f7a4a', '#6b3f8e', '#a8642a', '#2a7a7a', '#7a2a6b', '#4a4f8e', '#8a7a2a', '#5a3a2a'];
  var SKINS = ['#f2d0b0', '#e0b48c', '#c68e64', '#9a6644', '#6e4a32', '#f5dcc4'];
  var HATS = ['#3b3a7a', '#7a2a2a', '#2a5a3a', '#5a4a2a', '#2a4a6a', '#6a2a5a'];
  var ORBS = ['#7fe8ff', '#ffd36b', '#c98bff', '#8dff9c', '#ff8bd1'];

  function lookOf(agent) {
    var h = hash(agent.avatarSeed || agent.id || agent.name || '');
    return {
      cls: CLASSES[h % CLASSES.length],
      cloak: CLOAKS[(h >>> 4) % CLOAKS.length],
      skin: SKINS[(h >>> 9) % SKINS.length],
      hat: HATS[(h >>> 13) % HATS.length],
      orb: ORBS[(h >>> 17) % ORBS.length],
      seed: (h % 1000) / 1000
    };
  }

  function knowsLore(agent) {
    var bases = (data.knowledge && data.knowledge.bases) || [];
    for (var i = 0; i < bases.length; i++) if ((bases[i].agentIds || []).indexOf(agent.id) >= 0) return true;
    return false;
  }
  function mirrorAgents() {
    return (data.agents || []).filter(function (a) {
      return a.hasComputer;
    }).slice(0, MIRRORS.length);
  }
  // Where an agent's hero belongs and what it does there.
  function duty(agent) {
    var status = statusOf(agent);
    if (status === 'Disabled') return { place: 'inn', pose: 'sleep' };
    if (status === 'Error') return { place: 'shrine', pose: 'kneel' };
    if (status === 'WaitingForInput' || agent.pending > 0) return { place: 'guild', pose: 'wait' };
    if (status === 'Running') {
      if ((agent.delegatingTo || []).length) return { place: 'rookery', pose: 'raven' };
      var mirror = mirrorAgents().indexOf(agent);
      if (mirror >= 0) return { place: 'hall', pose: 'scry', spot: mirror };
      if (knowsLore(agent)) return { place: 'library', pose: 'read' };
      return { place: 'forge', pose: 'work' };
    }
    return null; // idle: roams
  }
  var ROAM = ['fire', 'fire', 'fire', 'fire', 'market', 'dock', 'library', 'fields', 'treasury'];
  function roamPose(place) {
    return place === 'fire' ? 'rest' : place === 'dock' ? 'fish' : place === 'library' ? 'read' : 'stand';
  }

  function spotFor(hero, place, index) {
    var spots = PLACES[place].spots;
    var taken = {};
    heroes.forEach(function (other) {
      if (other !== hero && other.target === place) taken[other.spot] = true;
    });
    if (index !== undefined) return index;
    for (var i = 0; i < spots.length; i++) if (!taken[i]) return i;
    return Math.floor(hero.look.seed * spots.length);
  }

  function send(hero, place, pose, index, teleport) {
    var spot = spotFor(hero, place, index);
    var target = PLACES[place].spots[spot % PLACES[place].spots.length];
    var jitter = (hero.look.seed - 0.5) * 0.3;
    hero.spot = spot;
    hero.pose = 'walk';
    hero.nextPose = pose;
    if (teleport || still || hero.target === null) {
      hero.x = target[0];
      hero.y = target[1];
      hero.path = [];
      hero.pose = pose;
    } else if (hero.target === place) {
      hero.path = [target];
    } else {
      var path = [];
      var from = PLACES[hero.target].route.slice().reverse();
      var to = PLACES[place].route;
      from.concat(to).forEach(function (p) {
        path.push([p[0], p[1] === LANE ? LANE + jitter : p[1]]);
      });
      path.push(target);
      hero.path = path;
    }
    hero.target = place;
  }

  function syncHeroes() {
    var seen = {};
    (data.agents || []).slice(0, 24).forEach(function (agent) {
      seen[agent.id] = true;
      var hero = heroes.get(agent.id);
      if (!hero) {
        hero = { id: agent.id, look: lookOf(agent), x: 0, y: 0, path: [], pose: 'stand', target: null, spot: 0, step: 0, flip: false, roamAt: 0, bubble: null, bubbleUntil: 0, duty: '' };
        heroes.set(agent.id, hero);
      }
      var first = hero.target === null;
      hero.agent = agent;
      var d = duty(agent);
      var key = d ? d.place + ':' + d.pose + ':' + (d.spot === undefined ? '' : d.spot) : 'roam';
      if (key !== hero.duty) {
        hero.duty = key;
        if (d) {
          send(hero, d.place, d.pose, d.spot, first);
          if (!first) say(hero, bubbleFor(agent), 5);
        } else {
          var place = first ? ROAM[Math.floor(hero.look.seed * ROAM.length)] : 'fire';
          send(hero, place, roamPose(place), undefined, first);
          hero.roamAt = clock + 8 + hero.look.seed * 14;
        }
      }
    });
    heroes.forEach(function (hero, id) {
      if (!seen[id]) heroes.delete(id);
    });
  }

  function bubbleFor(agent) {
    var status = statusOf(agent);
    if (status === 'WaitingForInput' || agent.pending > 0) return agent.activity || 'I need your answer!';
    if (status === 'Error') return agent.activity || 'Something broke…';
    if (status === 'Disabled') return 'Zzz…';
    if (status === 'Running') return agent.activity || 'On it!';
    return agent.activity || 'Resting by the fire.';
  }
  function say(hero, text, seconds) {
    if (!text) return;
    hero.bubble = shortText(text, 46);
    hero.bubbleUntil = clock + seconds;
  }

  function update(dt) {
    heroes.forEach(function (hero) {
      if (hero.path.length) {
        var next = hero.path[0];
        var dx = next[0] - hero.x;
        var dy = next[1] - hero.y;
        var dist = Math.sqrt(dx * dx + dy * dy);
        var speed = (statusOf(hero.agent) === 'Idle' ? 1.25 : 2.1) * dt;
        if (Math.abs(dx - dy) > 0.01) hero.flip = dx - dy < 0;
        if (dist <= speed) {
          hero.x = next[0];
          hero.y = next[1];
          hero.path.shift();
          if (!hero.path.length) {
            hero.pose = hero.nextPose;
            faceWork(hero);
          }
        } else {
          hero.x += (dx / dist) * speed;
          hero.y += (dy / dist) * speed;
          hero.step += speed * 2.4;
        }
      } else if (hero.duty === 'roam' && clock > hero.roamAt) {
        var place = ROAM[Math.floor(Math.random() * ROAM.length)];
        send(hero, place, roamPose(place));
        hero.roamAt = clock + 12 + Math.random() * 18;
      }
    });
    if (clock > nextChatter) {
      var list = Array.from(heroes.values()).filter(function (h) {
        return !h.path.length && clock > h.bubbleUntil;
      });
      if (list.length) {
        var hero = list[Math.floor(Math.random() * list.length)];
        say(hero, bubbleFor(hero.agent), 4.5);
      }
      nextChatter = clock + 3.5 + Math.random() * 4;
    }
  }
  // Heroes at work face their work: the fire, the mirror, the board, the anvil.
  function faceWork(hero) {
    var targets = { fire: FIRE, guild: [12.5, 3.05], forge: [12.8, 12.6], shrine: [4.6, 13.6], dock: [1.8, 11.0] };
    var t = targets[hero.target];
    if (hero.target === 'hall') t = MIRRORS[hero.spot % MIRRORS.length];
    if (!t) return;
    var a = P(hero.x, hero.y);
    var b = P(t[0], t[1]);
    hero.flip = b[0] < a[0];
  }

  // ---------- time of day ----------
  function skyPhase() {
    var mode = options.sky || 'auto';
    if (mode === 'day') return { night: 0, dusk: 0 };
    if (mode === 'dusk') return { night: 0.35, dusk: 1 };
    if (mode === 'night') return { night: 1, dusk: 0 };
    var d = new Date();
    var h = d.getHours() + d.getMinutes() / 60;
    var night = h < 5 || h >= 21 ? 1 : h < 7 ? 1 - (h - 5) / 2 : h >= 18 ? (h - 18) / 3 : 0;
    var dusk = h >= 17 && h < 21 ? 1 - Math.abs(h - 19) / 2 : h >= 5 && h < 8 ? 1 - Math.abs(h - 6.3) / 1.7 : 0;
    return { night: Math.max(0, Math.min(1, night)), dusk: Math.max(0, Math.min(1, dusk)) };
  }

  // ---------- terrain (cached) ----------
  function tileColor(tx, ty, r) {
    var cx = tx + 0.5;
    var cy = ty + 0.5;
    if (inLake(cx, cy)) return null;
    if (inField(tx, ty)) return mix('#6b4a2b', '#7a5532', r);
    if (ROADS[tx + ',' + ty]) return mix('#b39a74', '#a58b66', r);
    if (inPlaza(cx, cy)) return mix('#a49a8a', '#948a7a', r);
    var shore = inLake(cx - 1, cy) || inLake(cx, cy - 1) || inLake(cx + 1, cy) || inLake(cx, cy + 1);
    if (shore) return mix('#cdb787', '#c2aa78', r);
    return mix('#5f9142', '#6fa04a', r);
  }

  function grass(tx, ty) {
    var cx = tx + 0.5;
    var cy = ty + 0.5;
    return !ROADS[tx + ',' + ty] && !inField(tx, ty) && !inPlaza(cx, cy) && !inLake(cx - 1, cy) && !inLake(cx, cy - 1) && !inLake(cx + 1, cy) && !inLake(cx, cy + 1);
  }

  function drawUnderside() {
    var L = P(0, N);
    var B = P(N, N);
    var R = P(N, 0);
    var lip = 26;
    // The rock below the island, narrowing to a point.
    var r = rng(11);
    var under = [[L[0], L[1] + lip]];
    for (var i = 1; i < 8; i++) {
      var t = i / 8;
      under.push([L[0] + (B[0] - L[0]) * t + (r() - 0.5) * 30, L[1] + lip + (B[1] - L[1]) * t + 30 + Math.sin(t * Math.PI) * 120 + r() * 40]);
    }
    under.push([B[0], B[1] + 190]);
    for (var k = 1; k < 8; k++) {
      var s = k / 8;
      under.push([B[0] + (R[0] - B[0]) * s + (r() - 0.5) * 30, B[1] + (R[1] - B[1]) * s + 30 + lip + Math.sin((1 - s) * Math.PI) * 120 + r() * 40]);
    }
    under.push([R[0], R[1] + lip]);
    var g = ctx.createLinearGradient(0, B[1], 0, B[1] + 200);
    g.addColorStop(0, '#5a4330');
    g.addColorStop(1, '#2a1f18');
    poly(under, g);
    // Strata.
    ctx.save();
    ctx.globalAlpha = 0.18;
    for (var s2 = 0; s2 < 5; s2++) {
      var off = lip + 18 + s2 * 22;
      line(L[0] + 30 + s2 * 25, L[1] + off, B[0], B[1] + off + 10, '#e9d2a8', 1.2);
      line(B[0], B[1] + off + 10, R[0] - 30 - s2 * 25, R[1] + off, '#1a120c', 1.2);
    }
    ctx.restore();
    // Hanging roots.
    for (var h = 0; h < 18; h++) {
      var u = r();
      var left = h % 2 === 0;
      var base = left ? [L[0] + (B[0] - L[0]) * u, L[1] + (B[1] - L[1]) * u + lip] : [B[0] + (R[0] - B[0]) * u, B[1] + (R[1] - B[1]) * u + lip];
      ctx.beginPath();
      ctx.moveTo(base[0], base[1]);
      ctx.quadraticCurveTo(base[0] + (r() - 0.5) * 12, base[1] + 14, base[0] + (r() - 0.5) * 10, base[1] + 18 + r() * 26);
      ctx.strokeStyle = 'rgba(70,90,40,0.7)';
      ctx.lineWidth = 1.2;
      ctx.stroke();
    }
    // The cliff faces under the grass.
    poly([L, B, [B[0], B[1] + lip], [L[0], L[1] + lip]], '#7a5a3c');
    poly([B, R, [R[0], R[1] + lip], [B[0], B[1] + lip]], '#5e442d');
    poly([L, B, [B[0], B[1] + 5], [L[0], L[1] + 5]], '#4d7a34');
    poly([B, R, [R[0], R[1] + 5], [B[0], B[1] + 5]], '#3f6a2c');
  }

  function drawTiles() {
    var r = rng(3);
    for (var ty = 0; ty < N; ty++) {
      for (var tx = 0; tx < N; tx++) {
        var v = r();
        var color = tileColor(tx, ty, v);
        var a = P(tx, ty);
        var b = P(tx + 1, ty);
        var c = P(tx + 1, ty + 1);
        var d = P(tx, ty + 1);
        if (!color) {
          poly([a, b, c, d], '#2f6a8f', '#2f6a8f', 0.8);
          continue;
        }
        poly([a, b, c, d], color, color, 0.8);
        if (ROADS[tx + ',' + ty]) {
          for (var s = 0; s < 6; s++) {
            var sp = P(tx + 0.15 + r() * 0.7, ty + 0.15 + r() * 0.7);
            ellipse(sp[0], sp[1], 3 + r() * 2.5, 1.6 + r() * 1.2, r() < 0.5 ? 'rgba(255,240,210,0.18)' : 'rgba(60,40,20,0.16)');
          }
        } else if (inField(tx, ty)) {
          for (var row = 0; row < 4; row++) {
            var p0 = P(tx + 0.1, ty + 0.15 + row * 0.24);
            var p1 = P(tx + 0.9, ty + 0.15 + row * 0.24);
            line(p0[0], p0[1], p1[0], p1[1], '#4a311c', 2);
            for (var cr = 0; cr < 5; cr++) {
              var cp = P(tx + 0.15 + cr * 0.17, ty + 0.15 + row * 0.24);
              line(cp[0], cp[1], cp[0], cp[1] - 5, cr % 2 ? '#8fbf4a' : '#c9b24a', 1.6);
            }
          }
        } else if (inPlaza(tx + 0.5, ty + 0.5)) {
          for (var q = 0; q < 4; q++) {
            var qp = P(tx + 0.2 + (q % 2) * 0.5, ty + 0.2 + Math.floor(q / 2) * 0.5);
            poly([qp, P(tx + 0.45 + (q % 2) * 0.5, ty + 0.2 + Math.floor(q / 2) * 0.5), P(tx + 0.45 + (q % 2) * 0.5, ty + 0.45 + Math.floor(q / 2) * 0.5), P(tx + 0.2 + (q % 2) * 0.5, ty + 0.45 + Math.floor(q / 2) * 0.5)], null, 'rgba(60,50,40,0.25)', 0.8);
          }
        } else if (grass(tx, ty)) {
          for (var t = 0; t < 4; t++) {
            var gp = P(tx + r(), ty + r());
            line(gp[0], gp[1], gp[0] + 1, gp[1] - 3, 'rgba(30,60,20,0.35)', 1);
          }
        }
      }
    }
    // The lake: deep in the middle, with a shore line.
    var lc = P(LAKE.x, LAKE.y);
    var lg = ctx.createRadialGradient(lc[0], lc[1], 4, lc[0], lc[1], 120);
    lg.addColorStop(0, '#1f4f75');
    lg.addColorStop(1, '#3a7ea6');
    ctx.save();
    ctx.beginPath();
    for (var ty2 = 0; ty2 < N; ty2++)
      for (var tx2 = 0; tx2 < N; tx2++) {
        if (!inLake(tx2 + 0.5, ty2 + 0.5)) continue;
        var w = [P(tx2, ty2), P(tx2 + 1, ty2), P(tx2 + 1, ty2 + 1), P(tx2, ty2 + 1)];
        ctx.moveTo(w[0][0], w[0][1]);
        ctx.lineTo(w[1][0], w[1][1]);
        ctx.lineTo(w[2][0], w[2][1]);
        ctx.lineTo(w[3][0], w[3][1]);
        ctx.closePath();
      }
    ctx.fillStyle = lg;
    ctx.fill();
    ctx.restore();
    // Decor on the grass.
    DECOR.forEach(function (d) {
      var p = P(d.x, d.y);
      if (d.kind === 'flowers') {
        var colors = ['#ffd6e8', '#fff3a8', '#c9b8ff', '#ff9a8a'];
        for (var f = 0; f < 4; f++) ellipse(p[0] + (f - 1.5) * 3.5, p[1] + (f % 2) * 2, 1.6, 1.2, colors[(f + Math.floor(d.tint * 4)) % 4]);
      } else if (d.kind === 'bush') {
        ellipse(p[0], p[1] + 1, 8, 3.5, 'rgba(0,0,0,0.18)');
        ellipse(p[0] - 3, p[1] - 3, 5, 4.5, '#3f7a34');
        ellipse(p[0] + 3, p[1] - 4, 5.5, 5, '#4a8a3c');
        ellipse(p[0] + 1, p[1] - 6, 3, 2.4, '#6aa852');
      } else {
        ellipse(p[0], p[1], 5, 2.6, '#8f8a80');
        ellipse(p[0] - 1, p[1] - 1.5, 3.5, 1.6, '#b0aa9e');
      }
    });
  }

  function buildTerrain() {
    terrain = document.createElement('canvas');
    terrain.width = canvas.width;
    terrain.height = canvas.height;
    var saved = ctx;
    ctx = terrain.getContext('2d');
    worldTransform();
    drawUnderside();
    drawTiles();
    ctx = saved;
  }

  // ---------- buildings and props ----------
  var lights = [];
  function light(x, y, radius, color, strength) {
    lights.push({ x: x, y: y, r: radius, c: color, s: strength });
  }

  function box(x0, y0, x1, y1, z, h, c) {
    poly([P(x0, y1, z), P(x1, y1, z), P(x1, y1, z + h), P(x0, y1, z + h)], c.l, 'rgba(20,12,6,0.35)');
    poly([P(x1, y1, z), P(x1, y0, z), P(x1, y0, z + h), P(x1, y1, z + h)], c.r, 'rgba(20,12,6,0.35)');
    poly([P(x0, y0, z + h), P(x1, y0, z + h), P(x1, y1, z + h), P(x0, y1, z + h)], c.t, 'rgba(20,12,6,0.25)');
  }
  function tones(c) {
    return { l: c, r: shade(c, -0.22), t: shade(c, 0.18) };
  }
  function courses(x0, y0, x1, y1, z, h, step) {
    ctx.save();
    ctx.globalAlpha = 0.16;
    for (var k = z + step; k < z + h; k += step) {
      var a = P(x0, y1, k);
      var b = P(x1, y1, k);
      var c = P(x1, y0, k);
      line(a[0], a[1], b[0], b[1], '#1a120c', 1);
      line(b[0], b[1], c[0], c[1], '#1a120c', 1);
    }
    ctx.restore();
  }
  function gable(x0, y0, x1, y1, h, rh, o, roof, wall) {
    var ym = (y0 + y1) / 2;
    poly([P(x0 - o, y0 - o, h), P(x1 + o, y0 - o, h), P(x1 + o, ym, h + rh), P(x0 - o, ym, h + rh)], shade(roof, -0.35));
    poly([P(x1, y0, h), P(x1, y1, h), P(x1, ym, h + rh)], wall, 'rgba(20,12,6,0.35)');
    poly([P(x0 - o, y1 + o, h), P(x1 + o, y1 + o, h), P(x1 + o, ym, h + rh), P(x0 - o, ym, h + rh)], roof, 'rgba(20,12,6,0.45)');
    ctx.save();
    ctx.globalAlpha = 0.22;
    for (var k = 1; k < 5; k++) {
      var t = k / 5;
      var a = P(x0 - o, y1 + o + (ym - y1 - o) * t, h + rh * t);
      var b = P(x1 + o, y1 + o + (ym - y1 - o) * t, h + rh * t);
      line(a[0], a[1], b[0], b[1], '#1a0d08', 1);
    }
    ctx.restore();
    var r0 = P(x0 - o, ym, h + rh);
    var r1 = P(x1 + o, ym, h + rh);
    line(r0[0], r0[1], r1[0], r1[1], shade(roof, -0.45), 2);
  }
  function pyramid(x0, y0, x1, y1, h, rh, o, roof) {
    var a = P((x0 + x1) / 2, (y0 + y1) / 2, h + rh);
    var c0 = P(x0 - o, y0 - o, h);
    var c1 = P(x1 + o, y0 - o, h);
    var c2 = P(x1 + o, y1 + o, h);
    var c3 = P(x0 - o, y1 + o, h);
    poly([c3, c0, a], shade(roof, -0.4));
    poly([c0, c1, a], shade(roof, -0.4));
    poly([c3, c2, a], roof, 'rgba(20,12,6,0.4)');
    poly([c2, c1, a], shade(roof, -0.25), 'rgba(20,12,6,0.4)');
    return a;
  }
  function cylinder(cx, cy, z, r, h, color) {
    var c = P(cx, cy, z);
    var rx = r * 45.25;
    var ry = r * 22.63;
    var g = ctx.createLinearGradient(c[0] - rx, 0, c[0] + rx, 0);
    g.addColorStop(0, shade(color, 0.05));
    g.addColorStop(0.35, shade(color, 0.18));
    g.addColorStop(1, shade(color, -0.35));
    ctx.beginPath();
    ctx.moveTo(c[0] - rx, c[1] - h);
    ctx.lineTo(c[0] - rx, c[1]);
    ctx.ellipse(c[0], c[1], rx, ry, 0, Math.PI, 0, true);
    ctx.lineTo(c[0] + rx, c[1] - h);
    ctx.closePath();
    ctx.fillStyle = g;
    ctx.fill();
    ctx.strokeStyle = 'rgba(20,12,6,0.35)';
    ctx.stroke();
    ctx.save();
    ctx.globalAlpha = 0.14;
    for (var k = 12; k < h; k += 12) {
      ctx.beginPath();
      ctx.ellipse(c[0], c[1] - k, rx, ry, 0, Math.PI, 0, true);
      ctx.strokeStyle = '#1a120c';
      ctx.stroke();
    }
    ctx.restore();
    ellipse(c[0], c[1] - h, rx, ry, shade(color, 0.12), 'rgba(20,12,6,0.3)');
    return { x: c[0], y: c[1], rx: rx, ry: ry };
  }
  function cone(cx, cy, z, r, rh, color) {
    var c = P(cx, cy, z);
    var rx = r * 45.25;
    var ry = r * 22.63;
    var g = ctx.createLinearGradient(c[0] - rx, 0, c[0] + rx, 0);
    g.addColorStop(0, shade(color, 0.1));
    g.addColorStop(0.35, shade(color, 0.25));
    g.addColorStop(1, shade(color, -0.4));
    ctx.beginPath();
    ctx.moveTo(c[0] - rx, c[1]);
    ctx.lineTo(c[0], c[1] - rh);
    ctx.lineTo(c[0] + rx, c[1]);
    ctx.ellipse(c[0], c[1], rx, ry, 0, 0, Math.PI, false);
    ctx.closePath();
    ctx.fillStyle = g;
    ctx.fill();
    ctx.strokeStyle = 'rgba(20,12,6,0.4)';
    ctx.stroke();
    return [c[0], c[1] - rh];
  }
  function windowOn(face, gx, gy, z, w, h, lit, night) {
    onFace(face, gx, gy, z, function () {
      var glow = lit ? mix('#3a4660', '#ffcf6e', night) : '#2c3448';
      ctx.beginPath();
      ctx.moveTo(-w / 2, 0);
      ctx.lineTo(-w / 2, -h + w / 2);
      ctx.arc(0, -h + w / 2, w / 2, Math.PI, 0);
      ctx.lineTo(w / 2, 0);
      ctx.closePath();
      ctx.fillStyle = glow;
      ctx.fill();
      ctx.strokeStyle = '#3a2614';
      ctx.lineWidth = 1.5;
      ctx.stroke();
      line(0, 0, 0, -h, 'rgba(58,38,20,0.8)', 1);
    });
    if (lit) {
      var p = P(gx, gy, z + h / 2);
      light(p[0], p[1], 26, '255,190,90', 0.55 * night);
    }
  }
  function door(face, gx, gy, w, h) {
    onFace(face, gx, gy, 0, function () {
      ctx.beginPath();
      ctx.moveTo(-w / 2, 0);
      ctx.lineTo(-w / 2, -h + w / 2);
      ctx.arc(0, -h + w / 2, w / 2, Math.PI, 0);
      ctx.lineTo(w / 2, 0);
      ctx.closePath();
      ctx.fillStyle = '#5a3a22';
      ctx.fill();
      ctx.strokeStyle = '#2a180c';
      ctx.lineWidth = 1.5;
      ctx.stroke();
      line(0, 0, 0, -h + 2, '#3a2412', 1);
      ellipse(w / 4, -h / 2.4, 1.1, 1.1, '#e0b450');
    });
  }
  function banner(face, gx, gy, z, color, crest) {
    onFace(face, gx, gy, z, function () {
      var sway = still ? 0 : Math.sin(clock * 1.6 + gx) * 1.2;
      ctx.beginPath();
      ctx.moveTo(-6, 0);
      ctx.lineTo(6, 0);
      ctx.lineTo(6 + sway, 22);
      ctx.lineTo(sway, 17);
      ctx.lineTo(-6 + sway, 22);
      ctx.closePath();
      ctx.fillStyle = color;
      ctx.fill();
      ctx.strokeStyle = '#d9a441';
      ctx.lineWidth = 1;
      ctx.stroke();
      line(-8, 0, 8, 0, '#3a2614', 2);
      ctx.fillStyle = '#f2d27a';
      ctx.font = 'bold 9px Georgia, serif';
      ctx.textAlign = 'center';
      ctx.fillText(crest, sway / 2, 12);
    });
  }
  function smoke(x, y, color, strength) {
    if (strength <= 0) return;
    for (var i = 0; i < 6; i++) {
      var t = (clock * 0.22 + i / 6) % 1;
      var r = 4 + t * 11;
      ctx.globalAlpha = (1 - t) * 0.45 * strength;
      ellipse(x + Math.sin(t * 4 + i) * 6 + t * 14, y - t * 70, r, r * 0.85, color);
    }
    ctx.globalAlpha = 1;
  }
  function hitBox(x0, y0, x1, y1, depth, info) {
    hits.push({ x0: x0, y0: y0, x1: x1, y1: y1, depth: depth, info: info });
  }

  function drawLibrary(env) {
    var bases = (data.knowledge && data.knowledge.bases) || [];
    var tomes = Math.max(1, Math.min(6, bases.length));
    var top = P(3, 4, 132);
    function drawTomes(front) {
      for (var i = 0; i < tomes; i++) {
        var a = (still ? 0 : clock * 0.35) + (i * Math.PI * 2) / tomes;
        var inFront = Math.sin(a) > 0;
        if (inFront !== front) continue;
        var x = top[0] + Math.cos(a) * 62;
        var y = top[1] + Math.sin(a) * 18 + (still ? 0 : Math.sin(clock * 1.3 + i) * 3);
        var lit = bases[i] ? 1 : 0.35;
        ctx.globalAlpha = lit;
        ctx.save();
        ctx.translate(x, y);
        ctx.rotate(Math.sin(a) * 0.15);
        poly([[-9, -3], [0, -6], [0, 4], [-9, 7]], '#f6ead0', '#5a3a22');
        poly([[9, -3], [0, -6], [0, 4], [9, 7]], '#efe0bc', '#5a3a22');
        line(-6, -1, -2, -2.5, 'rgba(90,60,40,0.6)', 0.8);
        line(-6, 2, -2, 0.5, 'rgba(90,60,40,0.6)', 0.8);
        line(2, -2.5, 6, -1, 'rgba(90,60,40,0.6)', 0.8);
        ctx.restore();
        ctx.globalAlpha = 1;
        light(x, y, 22, '140,200,255', 0.35 * lit * (0.4 + env.night));
      }
    }
    drawTomes(false);
    var t = cylinder(3, 4, 0, 0.95, 150, '#a39c8e');
    // Balcony ring.
    ctx.beginPath();
    ctx.ellipse(t.x, t.y - 104, t.rx * 1.12, t.ry * 1.12, 0, 0, Math.PI);
    ctx.lineTo(t.x - t.rx * 1.12, t.y - 98);
    ctx.ellipse(t.x, t.y - 98, t.rx * 1.12, t.ry * 1.12, 0, Math.PI, 0, true);
    ctx.fillStyle = '#7d7568';
    ctx.fill();
    // Rune windows.
    var rune = mix('#3d5a8a', '#9fe0ff', 0.4 + env.night * 0.6);
    [[-0.45, 40], [0.1, 70], [0.5, 40], [-0.2, 120], [0.35, 122]].forEach(function (w) {
      var x = t.x + w[0] * t.rx;
      var y = t.y + Math.sqrt(1 - w[0] * w[0]) * t.ry - w[1];
      ctx.beginPath();
      ctx.moveTo(x - 4, y + 6);
      ctx.lineTo(x - 4, y - 5);
      ctx.arc(x, y - 5, 4, Math.PI, 0);
      ctx.lineTo(x + 4, y + 6);
      ctx.closePath();
      ctx.fillStyle = rune;
      ctx.fill();
      ctx.strokeStyle = '#3a3a3a';
      ctx.stroke();
      light(x, y, 22, '140,210,255', 0.5 * env.night + 0.1);
    });
    // Door.
    var d = P(3.2, 4.95);
    ctx.beginPath();
    ctx.moveTo(d[0] - 8, d[1]);
    ctx.lineTo(d[0] - 8, d[1] - 16);
    ctx.arc(d[0], d[1] - 16, 8, Math.PI, 0);
    ctx.lineTo(d[0] + 8, d[1]);
    ctx.closePath();
    ctx.fillStyle = '#4a2f1c';
    ctx.fill();
    ctx.strokeStyle = '#d9a441';
    ctx.stroke();
    var apex = cone(3, 4, 150, 1.12, 84, '#2d3f7a');
    // Finial and star.
    line(apex[0], apex[1], apex[0], apex[1] - 14, '#d9a441', 2);
    var tw = still ? 1 : 0.75 + Math.sin(clock * 3) * 0.25;
    ctx.save();
    ctx.translate(apex[0], apex[1] - 18);
    ctx.rotate(still ? 0 : clock * 0.6);
    poly([[0, -6 * tw], [1.6, -1.6], [6 * tw, 0], [1.6, 1.6], [0, 6 * tw], [-1.6, 1.6], [-6 * tw, 0], [-1.6, -1.6]], '#ffe08a');
    ctx.restore();
    light(apex[0], apex[1] - 18, 30, '255,220,140', 0.4 + env.night * 0.5);
    drawTomes(true);
    hitBox(t.x - t.rx * 1.6, apex[1] - 26, t.x + t.rx * 1.6, t.y + t.ry, 7, { kind: 'library' });
  }

  function drawClockTower(env) {
    var x0 = 4.9, y0 = 1.2, x1 = 6.1, y1 = 2.4;
    box(x0, y0, x1, y1, 0, 22, tones('#8a8070'));
    box(x0 + 0.05, y0 + 0.05, x1 - 0.05, y1 - 0.05, 22, 96, tones('#b8ad97'));
    courses(x0 + 0.05, y0 + 0.05, x1 - 0.05, y1 - 0.05, 22, 96, 10);
    door('L', 5.5, y1, 12, 20);
    windowOn('L', 5.5, y1 - 0.05, 50, 7, 14, true, env.night);
    windowOn('R', x1 - 0.05, 1.8, 50, 7, 14, true, env.night);
    // Belfry: open arches with the bell.
    box(x0, y0, x1, y1, 118, 4, tones('#8a8070'));
    var next = nextJob();
    var soon = next && next.inMinutes <= 2;
    var swing = soon && !still ? Math.sin(clock * 6) * 0.35 : 0;
    onFace('L', 5.5, y1, 122, function () {
      ctx.fillStyle = '#1e1a22';
      ctx.fillRect(-12, -24, 24, 24);
      ctx.save();
      ctx.translate(0, -22);
      ctx.rotate(swing);
      ctx.beginPath();
      ctx.moveTo(-6, 14);
      ctx.quadraticCurveTo(-6, 2, 0, 2);
      ctx.quadraticCurveTo(6, 2, 6, 14);
      ctx.closePath();
      ctx.fillStyle = '#e0b450';
      ctx.fill();
      ctx.restore();
    });
    onFace('R', x1, 1.8, 122, function () {
      ctx.fillStyle = '#1e1a22';
      ctx.fillRect(-12, -24, 24, 24);
    });
    box(x0, y0, x1, y1, 146, 4, tones('#8a8070'));
    // Clock faces with the real time.
    var now = new Date();
    var hours = (now.getHours() % 12) + now.getMinutes() / 60;
    var minutes = now.getMinutes() + now.getSeconds() / 60;
    ['L', 'R'].forEach(function (face) {
      var gx = face === 'L' ? 5.5 : x1 - 0.05;
      var gy = face === 'L' ? y1 - 0.05 : 1.8;
      onFace(face, gx, gy, 96, function () {
        ellipse(0, 0, 13, 13, '#f3e6c4', '#5a3a22', 2);
        ellipse(0, 0, 15, 15, null, '#d9a441', 1.5);
        for (var i = 0; i < 12; i++) {
          var a = (i / 12) * Math.PI * 2;
          line(Math.sin(a) * 10, -Math.cos(a) * 10, Math.sin(a) * 12, -Math.cos(a) * 12, '#5a3a22', 1);
        }
        var ha = (hours / 12) * Math.PI * 2;
        var ma = (minutes / 60) * Math.PI * 2;
        line(0, 0, Math.sin(ha) * 6.5, -Math.cos(ha) * 6.5, '#2a180c', 2);
        line(0, 0, Math.sin(ma) * 10, -Math.cos(ma) * 10, '#2a180c', 1.4);
        ellipse(0, 0, 1.5, 1.5, '#d9a441');
      });
    });
    var apex = pyramid(x0, y0, x1, y1, 150, 46, 0.12, '#3b4a5e');
    line(apex[0], apex[1], apex[0], apex[1] - 12, '#d9a441', 2);
    poly([[apex[0], apex[1] - 12], [apex[0] + 9, apex[1] - 9], [apex[0], apex[1] - 6]], '#a32a2a');
    if (soon) {
      var p = P(5.5, y1, 110);
      light(p[0], p[1], 40, '255,220,120', 0.5);
    }
    var bl = P(x0, y1);
    var br = P(x1, y0);
    hitBox(bl[0] - 4, apex[1] - 14, br[0] + 4, P(x1, y1)[1], 3.6, { kind: 'clock' });
  }

  function drawHall(env) {
    var x0 = 7.8, y0 = 0.6, x1 = 10.2, y1 = 2.4;
    box(x0, y0, x1, y1, 0, 46, tones('#d8c9a6'));
    // Timber frame.
    ctx.save();
    ctx.globalAlpha = 0.85;
    for (var i = 0; i <= 6; i++) {
      var a = P(x0 + ((x1 - x0) * i) / 6, y1, 0);
      line(a[0], a[1], a[0], a[1] - 46, '#5a3a22', 2);
    }
    for (var j = 0; j <= 3; j++) {
      var b = P(x1, y0 + ((y1 - y0) * j) / 3, 0);
      line(b[0], b[1], b[0], b[1] - 46, '#4a2f1c', 2);
    }
    var m0 = P(x0, y1, 23);
    var m1 = P(x1, y1, 23);
    var m2 = P(x1, y0, 23);
    line(m0[0], m0[1], m1[0], m1[1], '#5a3a22', 2);
    line(m1[0], m1[1], m2[0], m2[1], '#4a2f1c', 2);
    ctx.restore();
    door('L', 9.0, y1, 14, 26);
    windowOn('L', 8.2, y1, 30, 8, 13, true, env.night);
    windowOn('L', 9.8, y1, 30, 8, 13, true, env.night);
    windowOn('R', x1, 1.5, 30, 8, 13, true, env.night);
    gable(x0, y0, x1, y1, 46, 34, 0.15, '#4b3b66', shade('#d8c9a6', -0.22));
    // A glass skylight on the roof, glowing with arcane light.
    var g0 = P(8.4, 1.55, 60);
    var g1 = P(9.6, 1.55, 60);
    var g2 = P(9.6, 2.1, 52);
    var g3 = P(8.4, 2.1, 52);
    var pulse = still ? 0.7 : 0.6 + Math.sin(clock * 2) * 0.2;
    poly([g0, g1, g2, g3], 'rgba(120,230,255,' + (0.45 + pulse * 0.3) + ')', '#d9a441', 1.2);
    light((g0[0] + g2[0]) / 2, (g0[1] + g2[1]) / 2, 40, '120,230,255', 0.25 + env.night * 0.45);
    // Chimney with violet smoke.
    box(9.7, 0.8, 10.0, 1.1, 46, 30, tones('#7d7568'));
    var ch = P(9.85, 0.95, 78);
    smoke(ch[0], ch[1], '#c8b8e8', 0.9);
    var p0 = P(x0, y1);
    var p1 = P(x1, y0);
    hitBox(p0[0], P(x0, (y0 + y1) / 2, 80)[1], p1[0], P(x1, y1)[1], 3.2, { kind: 'hall' });
  }

  function drawMirror(index, agent, env) {
    var m = MIRRORS[index];
    var base = P(m[0], m[1]);
    ellipse(base[0], base[1] + 1, 10, 4, 'rgba(0,0,0,0.25)');
    line(base[0] - 6, base[1], base[0] - 3, base[1] - 8, '#4a2f1c', 2);
    line(base[0] + 6, base[1], base[0] + 3, base[1] - 8, '#4a2f1c', 2);
    var live = agent.screen === 'live';
    var asleep = agent.screen === 'asleep';
    onFace('L', m[0], m[1], 26, function () {
      ellipse(0, 0, 11, 16, '#d9a441', '#6a4a1a', 1.5);
      ctx.save();
      ctx.beginPath();
      ctx.ellipse(0, 0, 8.5, 13.5, 0, 0, Math.PI * 2);
      ctx.clip();
      if (live) {
        var g = ctx.createLinearGradient(0, -14, 0, 14);
        g.addColorStop(0, '#bff4ff');
        g.addColorStop(1, '#4fb5d9');
        ctx.fillStyle = g;
        ctx.fillRect(-10, -15, 20, 30);
        // A screen in the mirror: a title bar and lines that scroll.
        ctx.fillStyle = 'rgba(20,40,70,0.8)';
        ctx.fillRect(-9, -11, 18, 3);
        var scroll = still ? 0 : (clock * 6) % 4;
        for (var k = 0; k < 6; k++) ctx.fillRect(-6, -5 + k * 4 - scroll, 6 + ((k * 7 + index * 3) % 7), 1.4);
        ctx.fillStyle = 'rgba(255,255,255,' + (still ? 0.2 : 0.15 + Math.sin(clock * 2 + index) * 0.1) + ')';
        ctx.fillRect(-10, -15 + ((clock * 9 + index * 7) % 30), 20, 3);
      } else {
        ctx.fillStyle = asleep ? '#2a2340' : '#1a1a22';
        ctx.fillRect(-10, -15, 20, 30);
        if (asleep) {
          ctx.fillStyle = '#e8e0ff';
          ctx.beginPath();
          ctx.arc(1, -2, 4, 0, Math.PI * 2);
          ctx.fill();
          ctx.fillStyle = '#2a2340';
          ctx.beginPath();
          ctx.arc(3, -3, 3.6, 0, Math.PI * 2);
          ctx.fill();
        }
      }
      ctx.restore();
      ellipse(0, -17, 2.2, 2.2, '#a32a2a');
    });
    var c = P(m[0], m[1], 26);
    if (live) light(c[0], c[1], 30, '140,230,255', 0.35 + env.night * 0.4);
    hitBox(c[0] - 12, c[1] - 22, c[0] + 12, base[1] + 2, m[0] + m[1] + 0.3, { kind: 'mirror', agent: agent });
  }

  function drawRookery(env) {
    var x0 = 14.6, y0 = 2.6, x1 = 15.4, y1 = 3.4;
    var posts = [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];
    posts.forEach(function (p, i) {
      if (i === 0) return;
      var a = P(p[0], p[1]);
      var b = P(p[0], p[1], 104);
      line(a[0], a[1], b[0], b[1], '#5a3a22', 3.5);
    });
    var a0 = P(x0, y1, 20);
    var a1 = P(x1, y1, 70);
    var b0 = P(x0, y1, 70);
    var b1 = P(x1, y1, 20);
    line(a0[0], a0[1], a1[0], a1[1], '#4a2f1c', 2);
    line(b0[0], b0[1], b1[0], b1[1], '#4a2f1c', 2);
    var c0 = P(x1, y1, 20);
    var c1 = P(x1, y0, 70);
    line(c0[0], c0[1], c1[0], c1[1], '#3a2412', 2);
    // Ladder.
    var l0 = P(14.85, y1 + 0.02, 0);
    for (var r = 0; r < 10; r++) {
      var ly = l0[1] - r * 10;
      line(l0[0] - 4, ly, l0[0] + 4, ly, '#7a5a3c', 1.4);
    }
    line(l0[0] - 4, l0[1], l0[0] - 4, l0[1] - 104, '#7a5a3c', 1.4);
    line(l0[0] + 4, l0[1], l0[0] + 4, l0[1] - 104, '#7a5a3c', 1.4);
    box(x0 - 0.15, y0 - 0.15, x1 + 0.15, y1 + 0.15, 104, 6, tones('#7a5a3c'));
    box(x0 + 0.1, y0 + 0.1, x1 - 0.1, y1 - 0.1, 110, 24, tones('#9a7a52'));
    onFace('L', 15.0, y1 - 0.1, 110, function () {
      ctx.fillStyle = '#20160e';
      ctx.beginPath();
      ctx.arc(0, -11, 6, 0, Math.PI * 2);
      ctx.fill();
    });
    var apex = pyramid(x0 + 0.1, y0 + 0.1, x1 - 0.1, y1 - 0.1, 134, 30, 0.2, '#8a6a32');
    line(apex[0], apex[1], apex[0], apex[1] - 10, '#3a2412', 2);
    // A raven perched on the rail when no delegation is under way.
    var flying = activeDelegations().length;
    var perch = P(x1 + 0.1, y1, 112);
    if (!flying) raven(perch[0], perch[1], 0, true);
    else
      for (var i = 0; i < Math.min(3, flying); i++) {
        var a = (still ? i : clock * 0.9 + i * 2.1);
        raven(apex[0] + Math.cos(a) * 34, apex[1] + 6 + Math.sin(a) * 10, a, false);
      }
    var p0 = P(x0, y1);
    var p1 = P(x1, y0);
    hitBox(p0[0] - 6, apex[1] - 14, p1[0] + 6, P(x1, y1)[1], 18, { kind: 'rookery' });
    void env;
  }

  function raven(x, y, phase, perched) {
    ctx.save();
    ctx.translate(x, y);
    if (perched) {
      ellipse(0, -4, 4, 3, '#16131c');
      ellipse(3, -7, 2.4, 2.2, '#16131c');
      poly([[5, -7.5], [8, -7], [5, -6.4]], '#d9a441');
      line(-3, -3, -7, 0, '#16131c', 2);
    } else {
      var flap = still ? 0.4 : Math.sin(clock * 10 + phase * 3);
      ctx.fillStyle = '#16131c';
      ctx.beginPath();
      ctx.moveTo(-9, -flap * 5);
      ctx.quadraticCurveTo(-4, -2, 0, 0);
      ctx.quadraticCurveTo(4, -2, 9, -flap * 5);
      ctx.quadraticCurveTo(4, 1, 0, 2.5);
      ctx.quadraticCurveTo(-4, 1, -9, -flap * 5);
      ctx.fill();
    }
    ctx.restore();
  }

  function drawGuild(env) {
    var x0 = 11.4, y0 = 0.6, x1 = 13.8, y1 = 2.6;
    box(x0, y0, x1, y1, 0, 26, tones('#9c9384'));
    courses(x0, y0, x1, y1, 0, 26, 9);
    box(x0, y0, x1, y1, 26, 32, tones('#c9a878'));
    ctx.save();
    ctx.globalAlpha = 0.85;
    for (var i = 0; i <= 5; i++) {
      var a = P(x0 + ((x1 - x0) * i) / 5, y1, 26);
      line(a[0], a[1], a[0], a[1] - 32, '#5a3a22', 2);
      var b = P(x1, y0 + ((y1 - y0) * i) / 5, 26);
      line(b[0], b[1], b[0], b[1] - 32, '#4a2f1c', 2);
    }
    ctx.restore();
    door('L', 12.6, y1, 16, 24);
    windowOn('L', 11.85, y1, 32, 8, 14, true, env.night);
    windowOn('L', 13.35, y1, 32, 8, 14, true, env.night);
    windowOn('R', x1, 1.2, 32, 8, 14, true, env.night);
    windowOn('R', x1, 2.0, 32, 8, 14, true, env.night);
    banner('L', 12.15, y1, 54, '#8e2a3a', '✦');
    banner('L', 13.05, y1, 54, '#8e2a3a', '✦');
    gable(x0, y0, x1, y1, 58, 40, 0.18, '#8e2f2f', shade('#c9a878', -0.22));
    // Lantern by the door.
    var lp = P(13.15, y1 + 0.05, 18);
    ellipse(lp[0], lp[1], 2.6, 3.4, mix('#7a6a4a', '#ffd27a', env.night));
    light(lp[0], lp[1], 28, '255,200,110', 0.6 * env.night);
    var p0 = P(x0, y1);
    var p1 = P(x1, y0);
    hitBox(p0[0], P(x0, (y0 + y1) / 2, 98)[1], p1[0], P(x1, y1)[1], 14.2, { kind: 'guild' });
  }

  function drawBoard(env) {
    var gx = 12.5, gy = 3.05;
    var b = P(gx, gy);
    ellipse(b[0], b[1] + 1, 16, 5, 'rgba(0,0,0,0.25)');
    var count = Math.min(6, (data.inbox && data.inbox.count) || 0);
    onFace('L', gx, gy, 0, function () {
      ctx.fillStyle = '#4a2f1c';
      ctx.fillRect(-15, -30, 3, 30);
      ctx.fillRect(12, -30, 3, 30);
      ctx.fillStyle = '#7a5a3c';
      ctx.fillRect(-16, -34, 32, 22);
      ctx.strokeStyle = '#3a2412';
      ctx.lineWidth = 1.5;
      ctx.strokeRect(-16, -34, 32, 22);
      poly([[-19, -34], [0, -42], [19, -34]], '#8e2f2f', '#3a2412');
      for (var i = 0; i < count; i++) {
        var nx = -13 + (i % 3) * 9.5;
        var ny = -32 + Math.floor(i / 3) * 10;
        ctx.save();
        ctx.translate(nx + 3.5, ny + 4);
        ctx.rotate(((i * 37) % 9 - 4) / 40);
        ctx.fillStyle = '#f3e6c4';
        ctx.fillRect(-3.5, -4, 7, 8.5);
        ctx.fillStyle = '#a32a2a';
        ctx.beginPath();
        ctx.arc(0, -3, 1.3, 0, Math.PI * 2);
        ctx.fill();
        line(-2, 0, 2, 0, 'rgba(60,40,20,0.6)', 0.7);
        line(-2, 2, 1.5, 2, 'rgba(60,40,20,0.6)', 0.7);
        ctx.restore();
      }
    });
    var top = P(gx, gy, 46);
    if (count) light(top[0], top[1] + 14, 30, '255,210,110', 0.25 + env.night * 0.3);
    hitBox(top[0] - 18, top[1] - 4, top[0] + 18, b[1] + 3, gx + gy + 0.2, { kind: 'board', mark: count > 0 });
  }

  function drawForge(env, working) {
    var x0 = 12.6, y0 = 10.2, x1 = 14.6, y1 = 12.0;
    box(x0, y0, x1, y1, 0, 34, tones('#6e655c'));
    courses(x0, y0, x1, y1, 0, 34, 8);
    // The furnace mouth on the front wall.
    var heat = working ? (still ? 0.9 : 0.75 + Math.sin(clock * 9) * 0.15) : 0.45;
    onFace('L', 13.6, y1, 0, function () {
      ctx.beginPath();
      ctx.moveTo(-14, 0);
      ctx.lineTo(-14, -14);
      ctx.arc(0, -14, 14, Math.PI, 0);
      ctx.lineTo(14, 0);
      ctx.closePath();
      ctx.fillStyle = '#2a1a12';
      ctx.fill();
      var g = ctx.createRadialGradient(0, -6, 2, 0, -6, 16);
      g.addColorStop(0, 'rgba(255,240,170,' + heat + ')');
      g.addColorStop(0.5, 'rgba(255,140,40,' + heat + ')');
      g.addColorStop(1, 'rgba(160,40,10,0)');
      ctx.fillStyle = g;
      ctx.fill();
    });
    var mouth = P(13.6, y1, 10);
    light(mouth[0], mouth[1], 56, '255,140,50', heat * (0.35 + env.night * 0.6));
    windowOn('R', x1, 11.1, 18, 7, 10, true, env.night);
    pyramid(x0, y0, x1, y1, 34, 22, 0.12, '#4a4652');
    box(13.9, 10.3, 14.4, 10.8, 30, 42, tones('#7d7568'));
    var ch = P(14.15, 10.55, 74);
    smoke(ch[0], ch[1], '#8a8590', 1);
    if (working && !still)
      for (var i = 0; i < 6; i++) {
        var t = (clock * 0.9 + i / 6) % 1;
        ctx.globalAlpha = 1 - t;
        ellipse(ch[0] + Math.sin(i * 7 + clock) * 6, ch[1] - t * 30, 1.2, 1.2, '#ffb347');
      }
    ctx.globalAlpha = 1;
    // Anvil.
    var an = P(12.8, 12.6);
    ellipse(an[0], an[1] + 1, 8, 3, 'rgba(0,0,0,0.3)');
    ctx.fillStyle = '#5a3a22';
    ctx.fillRect(an[0] - 3, an[1] - 7, 6, 7);
    poly([[an[0] - 8, an[1] - 7], [an[0] + 6, an[1] - 7], [an[0] + 9, an[1] - 10], [an[0] - 6, an[1] - 10]], '#3a3a42', '#1a1a20');
    var p0 = P(x0, y1);
    var p1 = P(x1, y0);
    hitBox(p0[0], P(x0, y0, 80)[1], p1[0], P(x1, y1)[1], 23.6, { kind: 'forge' });
  }

  function drawInn(env) {
    var x0 = 6.2, y0 = 11.8, x1 = 9.0, y1 = 13.6;
    box(x0, y0, x1, y1, 0, 50, tones('#e2d2b0'));
    ctx.save();
    ctx.globalAlpha = 0.85;
    for (var i = 0; i <= 6; i++) {
      var a = P(x0 + ((x1 - x0) * i) / 6, y1, 0);
      line(a[0], a[1], a[0], a[1] - 50, '#5a3a22', 2);
    }
    for (var j = 0; j <= 3; j++) {
      var b = P(x1, y0 + ((y1 - y0) * j) / 3, 0);
      line(b[0], b[1], b[0], b[1] - 50, '#4a2f1c', 2);
    }
    var m0 = P(x0, y1, 25);
    var m1 = P(x1, y1, 25);
    var m2 = P(x1, y0, 25);
    line(m0[0], m0[1], m1[0], m1[1], '#5a3a22', 2);
    line(m1[0], m1[1], m2[0], m2[1], '#4a2f1c', 2);
    ctx.restore();
    door('L', 7.6, y1, 14, 22);
    [6.7, 8.5].forEach(function (x) {
      windowOn('L', x, y1, 6, 8, 12, true, env.night);
      windowOn('L', x, y1, 32, 8, 12, true, env.night);
    });
    windowOn('L', 7.6, y1, 34, 8, 12, true, env.night);
    windowOn('R', x1, 12.3, 32, 8, 12, true, env.night);
    windowOn('R', x1, 13.1, 32, 8, 12, true, env.night);
    gable(x0, y0, x1, y1, 50, 36, 0.16, '#7a5230', shade('#e2d2b0', -0.22));
    box(6.6, 12.1, 6.9, 12.4, 50, 34, tones('#8a7a6a'));
    var ch = P(6.75, 12.25, 86);
    smoke(ch[0], ch[1], '#bdb5ad', 0.8);
    // A hanging sign with a moon: rest.
    onFace('R', x1 + 0.05, 13.45, 36, function () {
      line(0, 0, 14, 0, '#3a2412', 2);
      ctx.fillStyle = '#7a5a3c';
      ctx.fillRect(4, 2, 12, 11);
      ctx.strokeStyle = '#d9a441';
      ctx.strokeRect(4, 2, 12, 11);
      ctx.fillStyle = '#f2d27a';
      ctx.beginPath();
      ctx.arc(10, 7.5, 3.6, 0, Math.PI * 2);
      ctx.fill();
      ctx.fillStyle = '#7a5a3c';
      ctx.beginPath();
      ctx.arc(11.8, 6.3, 3.2, 0, Math.PI * 2);
      ctx.fill();
    });
    var p0 = P(x0, y1);
    var p1 = P(x1, y0);
    hitBox(p0[0], P(x0, (y0 + y1) / 2, 92)[1], p1[0], P(x1, y1)[1], 20.6, { kind: 'inn' });
  }

  function drawBench() {
    var a = P(6.75, 14.3);
    var b = P(8.75, 14.3);
    line(a[0], a[1] - 6, b[0], b[1] - 6, '#7a5a3c', 5);
    line(a[0], a[1], a[0], a[1] - 6, '#4a2f1c', 2);
    line(b[0], b[1], b[0], b[1] - 6, '#4a2f1c', 2);
  }

  function drawTreasury(env) {
    var x0 = 0.8, y0 = 6.2, x1 = 2.2, y1 = 7.6;
    box(x0 - 0.1, y0 - 0.1, x1 + 0.1, y1 + 0.1, 0, 6, tones('#bdb6a6'));
    box(x0, y0, x1, y1, 6, 34, tones('#e2dccd'));
    for (var i = 0; i < 4; i++) {
      var p = P(x0 + 0.18 + i * 0.35, y1 + 0.04, 6);
      ctx.fillStyle = '#f4efe4';
      ctx.fillRect(p[0] - 2.5, p[1] - 34, 5, 34);
      ctx.strokeStyle = 'rgba(60,50,40,0.3)';
      ctx.strokeRect(p[0] - 2.5, p[1] - 34, 5, 34);
    }
    door('L', 1.5, y1 + 0.02, 10, 18);
    box(x0 - 0.05, y0 - 0.05, x1 + 0.05, y1 + 0.05, 40, 5, tones('#cfc8b8'));
    var top = P(1.5, 6.9, 45);
    var g = ctx.createRadialGradient(top[0] - 8, top[1] - 22, 2, top[0], top[1] - 10, 36);
    g.addColorStop(0, '#fff1b0');
    g.addColorStop(0.5, '#e0b450');
    g.addColorStop(1, '#8a6420');
    ctx.beginPath();
    ctx.ellipse(top[0], top[1], 30, 30, 0, Math.PI, 0);
    ctx.ellipse(top[0], top[1], 30, 15, 0, 0, Math.PI);
    ctx.fillStyle = g;
    ctx.fill();
    line(top[0], top[1] - 30, top[0], top[1] - 40, '#8a6420', 2);
    ellipse(top[0], top[1] - 41, 2.4, 2.4, '#ffe08a');
    light(top[0], top[1] - 20, 30, '255,220,140', 0.15 + env.night * 0.2);
    var p0 = P(x0, y1);
    var p1 = P(x1, y0);
    hitBox(p0[0], top[1] - 44, p1[0], P(x1, y1)[1], 8.4, { kind: 'treasury' });
  }

  function drawCoins() {
    var usage = data.usage && data.usage.today;
    var cost = usage ? Number(usage.cost) || 0 : 0;
    var n = Math.max(0, Math.min(16, Math.round(Math.log10(cost * 100 + 1) * 6)));
    var p = P(2.6, 7.95);
    if (n) ellipse(p[0], p[1] + 1, 12, 4, 'rgba(0,0,0,0.25)');
    var r = rng(5);
    for (var i = 0; i < n; i++) {
      var layer = Math.floor(i / 5);
      var x = p[0] + (r() - 0.5) * (14 - layer * 4);
      var y = p[1] - layer * 2.5 + (r() - 0.5) * 3;
      ellipse(x, y, 4, 2, '#e0b450', '#8a6420', 0.8);
    }
    if (n && !still) {
      var t = (clock * 0.5) % 1;
      if (t < 0.2) {
        ctx.globalAlpha = 1 - t * 5;
        poly([[p[0] + 3, p[1] - 10], [p[0] + 4, p[1] - 7], [p[0] + 7, p[1] - 6], [p[0] + 4, p[1] - 5], [p[0] + 3, p[1] - 2], [p[0] + 2, p[1] - 5], [p[0] - 1, p[1] - 6], [p[0] + 2, p[1] - 7]], '#fff6c8');
        ctx.globalAlpha = 1;
      }
    }
    hitBox(p[0] - 14, p[1] - 14, p[0] + 14, p[1] + 4, 10.6, { kind: 'treasury' });
  }

  function drawShrine(env, troubled) {
    var c = [4.6, 13.6];
    var stones = [];
    for (var i = 0; i < 6; i++) {
      var a = (i / 6) * Math.PI * 2 + 0.3;
      stones.push({ x: c[0] + Math.cos(a) * 0.85, y: c[1] + Math.sin(a) * 0.85, h: 20 + ((i * 7) % 4) * 4 });
    }
    var draw = function (s) {
      box(s.x - 0.12, s.y - 0.12, s.x + 0.12, s.y + 0.12, 0, s.h, tones('#8f8a80'));
      var m = P(s.x - 0.12, s.y + 0.12, s.h - 4);
      ellipse(m[0] + 4, m[1] + 2, 4, 2, 'rgba(90,140,60,0.8)');
    };
    stones.filter(function (s) { return s.x + s.y < c[0] + c[1]; }).forEach(draw);
    var p = P(c[0], c[1]);
    var color = troubled ? '255,90,95' : '120,230,255';
    var bob = still ? 0 : Math.sin(clock * 1.5) * 3;
    ellipse(p[0], p[1], 9, 4.5, '#6e6a62');
    poly([[p[0], p[1] - 34 + bob], [p[0] + 7, p[1] - 20 + bob], [p[0], p[1] - 8 + bob], [p[0] - 7, p[1] - 20 + bob]], 'rgba(' + color + ',0.85)', 'rgba(255,255,255,0.7)');
    poly([[p[0], p[1] - 34 + bob], [p[0] + 7, p[1] - 20 + bob], [p[0], p[1] - 20 + bob]], 'rgba(255,255,255,0.35)');
    light(p[0], p[1] - 20, troubled ? 60 : 44, color, troubled ? 0.55 + (still ? 0 : Math.sin(clock * 4) * 0.15) : 0.25 + env.night * 0.35);
    stones.filter(function (s) { return s.x + s.y >= c[0] + c[1]; }).forEach(draw);
    hitBox(p[0] - 44, p[1] - 40, p[0] + 44, p[1] + 22, c[0] + c[1], { kind: 'shrine' });
  }

  function drawFire(env) {
    var p = P(FIRE[0], FIRE[1]);
    for (var s = 0; s < 8; s++) {
      var a = (s / 8) * Math.PI * 2;
      ellipse(p[0] + Math.cos(a) * 13, p[1] + Math.sin(a) * 6.5, 3.4, 2.4, s % 2 ? '#7d7568' : '#948c7e');
    }
    line(p[0] - 9, p[1] + 2, p[0] + 9, p[1] - 3, '#5a3a22', 4);
    line(p[0] - 9, p[1] - 3, p[0] + 9, p[1] + 2, '#4a2f1c', 4);
    var f = still ? 1 : 1 + Math.sin(clock * 11) * 0.12 + Math.sin(clock * 17) * 0.08;
    [['#c2401a', 11, 24], ['#ff8a2a', 8, 19], ['#ffd36b', 5, 12]].forEach(function (layer, i) {
      var w = layer[1];
      var h = layer[2] * f * (1 - i * 0.05);
      var sway = still ? 0 : Math.sin(clock * 7 + i) * 2;
      ctx.beginPath();
      ctx.moveTo(p[0] - w, p[1] - 1);
      ctx.quadraticCurveTo(p[0] - w, p[1] - h * 0.6, p[0] + sway, p[1] - h);
      ctx.quadraticCurveTo(p[0] + w, p[1] - h * 0.6, p[0] + w, p[1] - 1);
      ctx.closePath();
      ctx.fillStyle = layer[0];
      ctx.fill();
    });
    if (!still)
      for (var e = 0; e < 5; e++) {
        var t = (clock * 0.7 + e / 5) % 1;
        ctx.globalAlpha = 1 - t;
        ellipse(p[0] + Math.sin(e * 9 + clock * 2) * 8, p[1] - 14 - t * 36, 1.1, 1.1, '#ffcf6e');
      }
    ctx.globalAlpha = 1;
    light(p[0], p[1] - 10, 110, '255,150,60', 0.35 + env.night * 0.55 * f);
    hitBox(p[0] - 16, p[1] - 28, p[0] + 16, p[1] + 8, FIRE[0] + FIRE[1], { kind: 'fire' });
  }

  function drawLog(gx, gy, angle) {
    var p = P(gx, gy);
    ctx.save();
    ctx.translate(p[0], p[1]);
    ctx.rotate(angle);
    ellipse(0, 2, 13, 3, 'rgba(0,0,0,0.2)');
    ctx.fillStyle = '#6a4a2c';
    ctx.fillRect(-11, -6, 22, 6);
    ellipse(11, -3, 2.4, 3, '#c9a878', '#5a3a22');
    ctx.restore();
  }

  function drawStall(gx, gy, colors) {
    var x0 = gx - 0.35, y0 = gy - 0.3, x1 = gx + 0.35, y1 = gy + 0.3;
    [[x0, y1], [x1, y1], [x1, y0]].forEach(function (c) {
      var a = P(c[0], c[1]);
      line(a[0], a[1], a[0], a[1] - 26, '#5a3a22', 2);
    });
    box(x0, y0, x1, y1, 0, 10, tones('#8a6a42'));
    for (var i = 0; i < 3; i++) {
      var p = P(x0 + 0.15 + i * 0.2, y1 - 0.1, 10);
      ellipse(p[0], p[1] - 2, 3, 2.6, ['#d9452a', '#e8c24a', '#7cc46b'][(i + Math.floor(gx)) % 3]);
    }
    var ym = (y0 + y1) / 2;
    for (var s = 0; s < 4; s++) {
      var u0 = x0 - 0.1 + ((x1 - x0 + 0.2) * s) / 4;
      var u1 = x0 - 0.1 + ((x1 - x0 + 0.2) * (s + 1)) / 4;
      poly([P(u0, y1 + 0.12, 24), P(u1, y1 + 0.12, 24), P(u1, ym, 34), P(u0, ym, 34)], colors[s % 2], 'rgba(40,20,10,0.3)');
    }
  }

  function drawScarecrow() {
    var p = P(15.0, 14.4);
    line(p[0], p[1], p[0], p[1] - 30, '#5a3a22', 2);
    line(p[0] - 11, p[1] - 22, p[0] + 11, p[1] - 22, '#5a3a22', 2);
    poly([[p[0] - 6, p[1] - 24], [p[0] + 6, p[1] - 24], [p[0] + 5, p[1] - 10], [p[0] - 5, p[1] - 10]], '#8a5a3a');
    ellipse(p[0], p[1] - 30, 4.5, 4.5, '#e2c27a');
    poly([[p[0] - 8, p[1] - 33], [p[0] + 8, p[1] - 33], [p[0], p[1] - 41]], '#6a4a2c');
  }

  function drawDock() {
    var a = P(2.1, 10.0);
    var b = P(1.7, 11.2);
    ctx.save();
    ctx.lineCap = 'butt';
    line(a[0], a[1] - 2, b[0], b[1] - 2, '#7a5a3c', 11);
    for (var i = 0; i < 7; i++) {
      var t = i / 6;
      var x = a[0] + (b[0] - a[0]) * t;
      var y = a[1] + (b[1] - a[1]) * t - 2;
      line(x - 5, y - 2.5, x + 5, y + 2.5, 'rgba(40,24,12,0.5)', 1);
    }
    ctx.restore();
    line(b[0] - 6, b[1], b[0] - 6, b[1] + 6, '#4a2f1c', 2);
  }

  function drawLamp(gx, gy, env) {
    var p = P(gx, gy);
    ellipse(p[0], p[1] + 1, 4, 2, 'rgba(0,0,0,0.25)');
    line(p[0], p[1], p[0], p[1] - 26, '#2a2a30', 2);
    line(p[0], p[1] - 26, p[0] + 5, p[1] - 26, '#2a2a30', 1.5);
    ctx.fillStyle = mix('#6a6a5a', '#ffd27a', env.night);
    ctx.fillRect(p[0] + 3, p[1] - 25, 5, 6);
    light(p[0] + 5, p[1] - 22, 44, '255,200,110', 0.55 * env.night);
  }

  function drawTree(t) {
    var p = P(t.x, t.y);
    var s = t.size;
    ellipse(p[0] + 4 * s, p[1] + 1, 15 * s, 6 * s, 'rgba(0,0,0,0.2)');
    ctx.fillStyle = '#5a3a22';
    ctx.fillRect(p[0] - 2 * s, p[1] - 12 * s, 4 * s, 12 * s);
    if (t.kind === 'pine') {
      var dark = mix('#24502e', '#2e5a34', t.tint);
      var lit = mix('#3a7a44', '#4a8a4a', t.tint);
      for (var i = 0; i < 3; i++) {
        var y = p[1] - (10 + i * 13) * s;
        var w = (16 - i * 4) * s;
        poly([[p[0] - w, y], [p[0], y - 22 * s], [p[0] + w, y]], dark);
        poly([[p[0] - w, y], [p[0], y - 22 * s], [p[0] - 2 * s, y + 1]], lit);
      }
    } else {
      var leaf = mix('#3f7a34', '#5a8a2c', t.tint);
      ellipse(p[0] - 7 * s, p[1] - 22 * s, 11 * s, 10 * s, shade(leaf, -0.15));
      ellipse(p[0] + 7 * s, p[1] - 21 * s, 11 * s, 10 * s, shade(leaf, -0.25));
      ellipse(p[0], p[1] - 31 * s, 12 * s, 11 * s, leaf);
      ellipse(p[0] - 4 * s, p[1] - 34 * s, 6 * s, 5 * s, shade(leaf, 0.2));
    }
  }

  // ---------- heroes ----------
  function drawHero(hero, env) {
    var agent = hero.agent;
    var look = hero.look;
    var p = P(hero.x, hero.y);
    var pose = hero.pose;
    var moving = hero.path.length > 0;
    var t = still ? 0 : clock;
    var walk = moving ? Math.sin(hero.step * Math.PI) : 0;
    var hovering = hover && hover.info.kind === 'hero' && hover.info.hero === hero;
    var status = statusOf(agent);
    ctx.save();
    ctx.translate(p[0], p[1]);
    // Rings: gold when hovered, red for an error, gold dashes when waiting.
    if (hovering || status === 'Error' || pose === 'wait') {
      var pulse = still ? 1 : 0.75 + Math.sin(clock * 4) * 0.25;
      ctx.save();
      ctx.globalAlpha = pulse;
      if (pose === 'wait' && !hovering) ctx.setLineDash([4, 3]);
      ellipse(0, 0, 13, 6.5, null, hovering ? '#ffd36b' : status === 'Error' ? '#ff5a5f' : '#f2c14e', 2);
      ctx.restore();
    }
    ctx.scale(1.25, 1.25);
    ellipse(0, 1, 9, 4, 'rgba(0,0,0,0.3)');
    if (pose === 'sleep') {
      // Asleep, sitting slumped on the bench.
      ctx.translate(0, -6);
      ctx.rotate(-0.25);
    }
    if (hero.flip) ctx.scale(-1, 1);
    var sit = pose === 'rest' || pose === 'sleep' || pose === 'fish';
    var kneel = pose === 'kneel';
    var bob = moving ? Math.abs(walk) * 1.5 : sit ? 0 : Math.sin(t * 2 + look.seed * 6) * 0.4;
    var lift = sit ? 5 : kneel ? 4 : 0;
    ctx.translate(0, lift - bob);
    // Legs.
    ctx.fillStyle = '#2a1d14';
    if (sit || kneel) {
      ctx.fillRect(-3, -6, 9, 3);
      ctx.fillRect(4, -6, 3, 6);
    } else {
      ctx.fillRect(-3.5, -8 - Math.max(0, walk) * 2, 3, 8);
      ctx.fillRect(0.5, -8 - Math.max(0, -walk) * 2, 3, 8);
    }
    // Back tool.
    var tool = look.cls.tool;
    // Body: a cloak with a trim and a belt.
    ctx.beginPath();
    ctx.moveTo(-5, -21);
    ctx.lineTo(5, -21);
    ctx.lineTo(7.5, -7);
    ctx.quadraticCurveTo(0, -5, -7.5, -7);
    ctx.closePath();
    var cloak = ctx.createLinearGradient(-7, 0, 7, 0);
    cloak.addColorStop(0, shade(look.cloak, 0.15));
    cloak.addColorStop(1, shade(look.cloak, -0.25));
    ctx.fillStyle = cloak;
    ctx.fill();
    ctx.strokeStyle = 'rgba(20,10,5,0.6)';
    ctx.lineWidth = 1;
    ctx.stroke();
    line(-7, -7.5, 7, -7.5, '#d9a441', 1.2);
    line(-5.5, -13, 5.5, -13, '#3a2412', 1.6);
    // Arms and what they hold.
    var swing = pose === 'work' && !still ? Math.sin(clock * 8 + look.seed * 6) : 0;
    ctx.lineCap = 'round';
    if (pose === 'work') {
      ctx.save();
      ctx.translate(4, -17);
      ctx.rotate(-0.6 + swing * 0.9);
      line(0, 0, 8, 0, look.skin, 2.4);
      line(8, 0, 8, -9, '#5a3a22', 1.8);
      ctx.fillStyle = '#4a4a52';
      ctx.fillRect(4.5, -13, 7, 4);
      ctx.restore();
      if (swing > 0.85 && !still)
        for (var s = 0; s < 4; s++) ellipse(13 + s * 2, -3 - s * 2.5, 1, 1, '#ffd36b');
    } else if (pose === 'read') {
      line(-2, -16, 5, -13, look.skin, 2.4);
      poly([[2, -15], [8, -17], [8, -11], [2, -9]], '#f6ead0', '#5a3a22');
      poly([[8, -17], [13, -15], [13, -9], [8, -11]], '#efe0bc', '#5a3a22');
      if (!still) ellipse(8, -18 - ((clock * 8) % 6), 0.9, 0.9, '#9fe0ff');
    } else if (pose === 'scry' || pose === 'raven') {
      var raise = pose === 'raven' ? -26 : -20;
      line(3, -17, 10, raise, look.skin, 2.4);
      if (pose === 'scry' && !still) {
        for (var k = 0; k < 3; k++) {
          var tt = (clock * 1.2 + k / 3) % 1;
          ctx.globalAlpha = 1 - tt;
          ellipse(12 + tt * 10, raise - tt * 4, 1.2, 1.2, '#9fe0ff');
        }
        ctx.globalAlpha = 1;
      }
      if (pose === 'raven') raven(11, raise - 1, clock, true);
    } else if (pose === 'fish') {
      line(3, -16, 8, -14, look.skin, 2.4);
      line(8, -14, 24, -30, '#6a4a2c', 1.4);
      var bobber = still ? 0 : Math.sin(clock * 2) * 1.5;
      ctx.beginPath();
      ctx.moveTo(24, -30);
      ctx.quadraticCurveTo(30, -14, 32, 6 + bobber);
      ctx.strokeStyle = 'rgba(240,240,240,0.6)';
      ctx.lineWidth = 0.6;
      ctx.stroke();
      ellipse(32, 6 + bobber, 1.6, 1.6, '#ff5a5f');
    } else if (pose === 'wait') {
      var wave = still ? 0 : Math.sin(clock * 6) * 3;
      line(3, -17, 9, -27 + wave, look.skin, 2.4);
    } else if (pose === 'rest') {
      line(3, -15, 8, -12, look.skin, 2.4);
      ellipse(9, -12, 2, 2.6, '#c9a878', '#5a3a22', 0.8);
    } else if (!kneel) {
      // Standing or walking: the class tool.
      if (tool === 'staff') {
        line(6, -1, 8, -33, '#6a4a2c', 1.8);
        ellipse(8, -35, 2.8, 2.8, look.orb);
      } else if (tool === 'sword' || tool === 'dagger') {
        line(5, -12, 9, -4 + (tool === 'dagger' ? -4 : 2), '#cfd6e0', 1.8);
        line(4, -13, 7, -11, '#d9a441', 1.6);
      } else if (tool === 'bow') {
        ctx.beginPath();
        ctx.arc(-1, -15, 9, -1.2, 1.2);
        ctx.strokeStyle = '#6a4a2c';
        ctx.lineWidth = 1.6;
        ctx.stroke();
      } else if (tool === 'lute') {
        ellipse(5, -12, 4, 3.4, '#a8642a', '#5a3a22');
        line(7, -14, 12, -20, '#5a3a22', 1.4);
      } else {
        line(5, -12, 10, -6, '#8a8a92', 2.2);
        ellipse(10.5, -5.5, 2, 2, '#8a8a92');
      }
      line(4, -18, 6, -12, look.skin, 2.2);
    }
    // Head.
    ellipse(0, -25, 4.8, 4.8, look.skin, 'rgba(40,20,10,0.5)');
    if (pose === 'sleep') line(0.5, -25, 3, -25, '#2a1d14', 0.9);
    else ellipse(2, -25.5, 0.8, 0.9, '#2a1d14');
    // Headgear.
    var hat = look.cls.hat;
    if (hat === 'wizard') {
      ctx.beginPath();
      ctx.moveTo(-7, -27.5);
      ctx.lineTo(7, -27.5);
      ctx.quadraticCurveTo(2, -36, -4, -44);
      ctx.closePath();
      ctx.fillStyle = look.hat;
      ctx.fill();
      ellipse(0, -27.5, 8, 2, shade(look.hat, -0.2));
      ellipse(0, -36, 1.2, 1.2, '#ffd36b');
    } else if (hat === 'helm') {
      ctx.beginPath();
      ctx.arc(0, -26, 5.6, Math.PI, 0);
      ctx.fillStyle = '#9aa3b0';
      ctx.fill();
      ctx.fillRect(3.5, -26, 2, 5);
      ctx.beginPath();
      ctx.moveTo(0, -31.5);
      ctx.quadraticCurveTo(-8, -36, -9, -28);
      ctx.strokeStyle = '#c23a3a';
      ctx.lineWidth = 2.2;
      ctx.stroke();
    } else if (hat === 'hood') {
      ctx.beginPath();
      ctx.arc(0, -25.5, 6.2, Math.PI * 0.95, Math.PI * 0.05);
      ctx.lineTo(-6, -20);
      ctx.closePath();
      ctx.fillStyle = shade(look.cloak, -0.2);
      ctx.fill();
    } else if (hat === 'circlet') {
      line(-5, -28, 5, -28, '#e0b450', 1.6);
      ellipse(0, -28.5, 1.4, 1.4, look.orb);
    } else if (hat === 'cap') {
      ellipse(0, -29, 6.5, 2.6, look.hat);
      ctx.beginPath();
      ctx.moveTo(-3, -30);
      ctx.quadraticCurveTo(-9, -38, -12, -34);
      ctx.strokeStyle = '#f2e6c8';
      ctx.lineWidth = 1.4;
      ctx.stroke();
    } else if (hat === 'antlers') {
      ctx.strokeStyle = '#c9a878';
      ctx.lineWidth = 1.4;
      ctx.beginPath();
      ctx.moveTo(-3, -29);
      ctx.lineTo(-6, -36);
      ctx.lineTo(-9, -37);
      ctx.moveTo(-5, -33);
      ctx.lineTo(-8, -32);
      ctx.moveTo(3, -29);
      ctx.lineTo(6, -36);
      ctx.lineTo(9, -37);
      ctx.moveTo(5, -33);
      ctx.lineTo(8, -32);
      ctx.stroke();
      line(-5, -28.5, 5, -28.5, '#5a8a3c', 1.6);
    } else if (hat === 'goggles') {
      line(-5, -26.5, 5, -26.5, '#5a3a22', 1.4);
      ellipse(2.4, -26.5, 1.9, 1.9, '#9fe0ff', '#d9a441', 0.8);
      ellipse(-1.2, -26.5, 1.9, 1.9, '#9fe0ff', '#d9a441', 0.8);
    }
    ctx.restore();
    // The hero's hit box in world coordinates; its label and status mark are drawn later in screen space.
    hitBox(p[0] - 14, p[1] - 56, p[0] + 14, p[1] + 6, hero.x + hero.y + 100, { kind: 'hero', hero: hero });
    void env;
  }

  // ---------- frame ----------
  function worldTransform() {
    ctx.setTransform(view.dpr * view.scale, 0, 0, view.dpr * view.scale, view.dpr * view.ox, view.dpr * view.oy);
  }
  function toScreen(x, y) {
    return [view.ox + x * view.scale, view.oy + y * view.scale];
  }

  function nextJob() {
    var list = (data.jobs && data.jobs.upcoming) || [];
    var best = null;
    list.forEach(function (j) {
      var at = Date.parse(j.nextRunAt);
      if (!isFinite(at)) return;
      if (!best || at < best.at) best = { job: j, at: at };
    });
    if (!best) return null;
    return { job: best.job, at: best.at, inMinutes: (best.at - Date.now()) / 60000 };
  }
  function activeDelegations() {
    return (data.delegations || []).filter(function (d) {
      return !d.endedAt && heroes.has(d.fromAgentId) && heroes.has(d.toAgentId);
    });
  }

  function drawSky(env) {
    var day = ['#8fcbe8', '#dff0f4'];
    var dusk = ['#4a4384', '#f3a96a'];
    var night = ['#0a0f2c', '#283063'];
    var top = mix(mix(day[0], dusk[0], env.dusk), night[0], env.night);
    var bottom = mix(mix(day[1], dusk[1], env.dusk), night[1], env.night);
    var g = ctx.createLinearGradient(0, 0, 0, view.h);
    g.addColorStop(0, top);
    g.addColorStop(1, bottom);
    ctx.fillStyle = g;
    ctx.fillRect(0, 0, view.w, view.h);
    if (env.night > 0.2) {
      var r = rng(19);
      for (var i = 0; i < 90; i++) {
        var x = r() * view.w;
        var y = r() * view.h * 0.75;
        var tw = still ? 0.7 : 0.5 + Math.sin(clock * 1.5 + i) * 0.4;
        ctx.globalAlpha = env.night * tw * (0.4 + r() * 0.6);
        ctx.fillStyle = '#fff8e0';
        ctx.fillRect(x, y, r() < 0.15 ? 2 : 1.2, r() < 0.15 ? 2 : 1.2);
      }
      ctx.globalAlpha = 1;
      // The moon.
      var mx = view.w * 0.86;
      var my = view.h * 0.14;
      ctx.globalAlpha = env.night;
      ellipse(mx, my, 16, 16, '#f6efd6');
      ellipse(mx + 6, my - 4, 14, 14, top);
      ctx.globalAlpha = 1;
    }
  }

  function drawClouds(env, front) {
    var r = rng(front ? 23 : 29);
    var count = front ? 3 : 6;
    for (var i = 0; i < count; i++) {
      var speed = 4 + r() * 6;
      var span = view.w + 300;
      var x = ((r() * span + (still ? 0 : clock * speed)) % span) - 150;
      var y = front ? view.h * (0.62 + r() * 0.3) : view.h * (0.08 + r() * 0.5);
      var w = 60 + r() * 90;
      ctx.globalAlpha = (front ? 0.35 : 0.55) * (1 - env.night * 0.6);
      var color = mix('#ffffff', '#6a6a9a', env.night);
      ellipse(x, y, w, w * 0.22, color);
      ellipse(x - w * 0.35, y + 3, w * 0.5, w * 0.18, color);
      ellipse(x + w * 0.3, y - 4, w * 0.55, w * 0.2, color);
    }
    ctx.globalAlpha = 1;
  }

  function drawWater(env) {
    // Glints on the lake and the waterfall over the edge.
    var r = rng(31);
    for (var i = 0; i < 14; i++) {
      var gx = LAKE.x + (r() - 0.5) * LAKE.rx * 1.5;
      var gy = LAKE.y + (r() - 0.5) * LAKE.ry * 1.5;
      if (!inLake(gx, gy)) continue;
      var p = P(gx, gy);
      var a = still ? 0.4 : 0.2 + (Math.sin(clock * 1.7 + i * 1.3) + 1) * 0.25;
      ctx.globalAlpha = a;
      line(p[0] - 5, p[1], p[0] + 5, p[1], '#cfefff', 1.2);
    }
    ctx.globalAlpha = 1;
    var e0 = P(0.5, N);
    var e1 = P(2.7, N);
    for (var k = 0; k < 16; k++) {
      var u = k / 15;
      var x = e0[0] + (e1[0] - e0[0]) * u;
      var y = e0[1] + (e1[1] - e0[1]) * u;
      var len = 120 + ((k * 37) % 50);
      var g = ctx.createLinearGradient(0, y, 0, y + len);
      g.addColorStop(0, 'rgba(160,215,245,0.9)');
      g.addColorStop(1, 'rgba(160,215,245,0)');
      ctx.fillStyle = g;
      ctx.fillRect(x - 2, y, 4, len);
      if (!still) {
        var off = (clock * 90 + k * 23) % len;
        ctx.fillStyle = 'rgba(255,255,255,0.55)';
        ctx.fillRect(x - 1, y + off, 2, 8);
      }
    }
    void env;
  }

  function drawRavens() {
    activeDelegations().forEach(function (d, i) {
      var a = heroes.get(d.fromAgentId);
      var b = heroes.get(d.toAgentId);
      var p = P(a.x, a.y, 30);
      var q = P(b.x, b.y, 30);
      // A faint golden thread between delegator and delegate.
      ctx.save();
      ctx.setLineDash([3, 5]);
      ctx.globalAlpha = 0.5;
      ctx.beginPath();
      var mx = (p[0] + q[0]) / 2;
      var my = Math.min(p[1], q[1]) - 70;
      ctx.moveTo(p[0], p[1]);
      ctx.quadraticCurveTo(mx, my, q[0], q[1]);
      ctx.strokeStyle = '#ffd36b';
      ctx.lineWidth = 1.2;
      ctx.stroke();
      ctx.restore();
      var t = still ? 0.5 : (clock * 0.25 + i * 0.37) % 1;
      var x = (1 - t) * (1 - t) * p[0] + 2 * (1 - t) * t * mx + t * t * q[0];
      var y = (1 - t) * (1 - t) * p[1] + 2 * (1 - t) * t * my + t * t * q[1];
      raven(x, y, i, false);
      // The scroll it carries.
      ctx.fillStyle = '#f3e6c4';
      ctx.fillRect(x - 2, y + 2, 4, 3);
    });
  }

  function drawLights(env) {
    ctx.setTransform(view.dpr, 0, 0, view.dpr, 0, 0);
    if (env.night > 0 || env.dusk > 0) {
      ctx.fillStyle = 'rgba(14,18,52,' + 0.52 * env.night + ')';
      ctx.fillRect(0, 0, view.w, view.h);
      if (env.dusk > 0) {
        ctx.fillStyle = 'rgba(255,140,70,' + 0.1 * env.dusk + ')';
        ctx.fillRect(0, 0, view.w, view.h);
      }
    }
    ctx.globalCompositeOperation = 'lighter';
    lights.forEach(function (l) {
      if (l.s <= 0.01 || l.r <= 0) return;
      var s = toScreen(l.x, l.y);
      var r = l.r * view.scale;
      var g = ctx.createRadialGradient(s[0], s[1], 0, s[0], s[1], r);
      g.addColorStop(0, 'rgba(' + l.c + ',' + Math.min(1, l.s) + ')');
      g.addColorStop(1, 'rgba(' + l.c + ',0)');
      ctx.fillStyle = g;
      ctx.fillRect(s[0] - r, s[1] - r, r * 2, r * 2);
    });
    ctx.globalCompositeOperation = 'source-over';
  }

  function roundRect(x, y, w, h, r) {
    ctx.beginPath();
    ctx.moveTo(x + r, y);
    ctx.arcTo(x + w, y, x + w, y + h, r);
    ctx.arcTo(x + w, y + h, x, y + h, r);
    ctx.arcTo(x, y + h, x, y, r);
    ctx.arcTo(x, y, x + w, y, r);
    ctx.closePath();
  }

  function drawLabels() {
    ctx.setTransform(view.dpr, 0, 0, view.dpr, 0, 0);
    var small = view.scale < 0.6;
    // The quest board's mark, unless a hero already waits there with their own.
    var waiting = Array.from(heroes.values()).some(function (h) {
      return h.target === 'guild';
    });
    if ((data.inbox && data.inbox.count) > 0 && !waiting) {
      var b = P(12.5, 3.05, 58);
      var s = toScreen(b[0], b[1]);
      var jump = still ? 0 : Math.abs(Math.sin(clock * 3)) * -5;
      mark(s[0], s[1] + jump, '!', '#f2c14e');
    }
    var list = Array.from(heroes.values()).sort(function (a, c) {
      return a.x + a.y - (c.x + c.y);
    });
    var placed = [];
    list.forEach(function (hero) {
      var p = P(hero.x, hero.y);
      var foot = toScreen(p[0], p[1]);
      var head = toScreen(p[0], p[1] - 60);
      var status = statusOf(hero.agent);
      if (hero.pose === 'wait' || status === 'WaitingForInput') {
        var jump = still ? 0 : Math.abs(Math.sin(clock * 3 + hero.look.seed * 5)) * -4;
        mark(head[0], head[1] + jump, '!', '#f2c14e');
      } else if (status === 'Error') {
        mark(head[0], head[1], '✖', '#ff5a5f');
      } else if (hero.pose === 'sleep') {
        ctx.font = 'italic bold 12px Georgia, serif';
        ctx.fillStyle = 'rgba(230,230,255,0.9)';
        var z = still ? 0 : (clock * 0.8) % 1;
        ctx.globalAlpha = 1 - z * 0.6;
        ctx.fillText('z', head[0] + 6, head[1] + 10 - z * 10);
        ctx.fillText('Z', head[0] + 11, head[1] + 2 - z * 10);
        ctx.globalAlpha = 1;
      } else {
        var gy = head[1] + 10;
        ctx.beginPath();
        ctx.moveTo(head[0], gy - 5);
        ctx.lineTo(head[0] + 4, gy);
        ctx.lineTo(head[0], gy + 5);
        ctx.lineTo(head[0] - 4, gy);
        ctx.closePath();
        ctx.fillStyle = STATUS[status].color;
        ctx.fill();
        ctx.strokeStyle = 'rgba(20,10,5,0.8)';
        ctx.lineWidth = 1;
        ctx.stroke();
      }
      if (options.names !== false && !small) {
        var name = shortText(hero.agent.name, 18);
        ctx.font = '600 11px Georgia, "Times New Roman", serif';
        var w = ctx.measureText(name).width + 10;
        var ly = foot[1] + 5;
        // Names that would cover each other move down a line.
        for (var tries = 0; tries < 4; tries++) {
          var clash = placed.some(function (r) {
            return foot[0] - w / 2 < r[0] + r[2] && foot[0] + w / 2 > r[0] && ly < r[1] + 15 && ly + 15 > r[1];
          });
          if (!clash) break;
          ly += 16;
        }
        placed.push([foot[0] - w / 2, ly, w]);
        roundRect(foot[0] - w / 2, ly, w, 15, 3);
        ctx.fillStyle = 'rgba(26,17,11,0.78)';
        ctx.fill();
        ctx.strokeStyle = 'rgba(217,164,65,0.7)';
        ctx.lineWidth = 1;
        ctx.stroke();
        ctx.fillStyle = '#f3e6c4';
        ctx.textAlign = 'center';
        ctx.fillText(name, foot[0], ly + 11);
        ctx.textAlign = 'start';
      }
    });
    // Speech bubbles on top.
    list.forEach(function (hero) {
      var show = hero.bubble && (still ? hero.pose === 'wait' || statusOf(hero.agent) === 'Error' : clock < hero.bubbleUntil);
      if (!show) return;
      var p = P(hero.x, hero.y);
      var at = toScreen(p[0], p[1] - 68);
      ctx.font = 'italic 12px Georgia, "Times New Roman", serif';
      var text = hero.bubble;
      var w = Math.min(200, ctx.measureText(text).width + 14);
      var x = Math.max(4, Math.min(view.w - w - 4, at[0] - w / 2));
      var y = at[1] - 24;
      roundRect(x, y, w, 20, 6);
      ctx.fillStyle = '#f6ead0';
      ctx.fill();
      ctx.strokeStyle = '#5a3a22';
      ctx.lineWidth = 1.2;
      ctx.stroke();
      ctx.beginPath();
      ctx.moveTo(at[0] - 4, y + 20);
      ctx.lineTo(at[0], y + 26);
      ctx.lineTo(at[0] + 4, y + 20);
      ctx.fillStyle = '#f6ead0';
      ctx.fill();
      ctx.fillStyle = '#2b1d10';
      ctx.save();
      ctx.beginPath();
      ctx.rect(x + 4, y, w - 8, 20);
      ctx.clip();
      ctx.fillText(text, x + 7, y + 14);
      ctx.restore();
    });
  }
  function mark(x, y, glyph, color) {
    ctx.font = 'bold 20px Georgia, serif';
    ctx.textAlign = 'center';
    ctx.lineWidth = 4;
    ctx.strokeStyle = '#1a110b';
    ctx.strokeText(glyph, x, y);
    ctx.fillStyle = color;
    ctx.fillText(glyph, x, y);
    ctx.textAlign = 'start';
  }

  function render() {
    if (!view.w || !view.h) return;
    var env = skyPhase();
    lights = [];
    hits = [];
    ctx.setTransform(view.dpr, 0, 0, view.dpr, 0, 0);
    ctx.clearRect(0, 0, view.w, view.h);
    drawSky(env);
    drawClouds(env, false);
    if (!terrain) buildTerrain();
    ctx.setTransform(1, 0, 0, 1, 0, 0);
    ctx.drawImage(terrain, 0, 0);
    worldTransform();
    drawWater(env);
    drawDock();

    var working = false;
    heroes.forEach(function (h) {
      if (h.target === 'forge' && !h.path.length) working = true;
    });
    var troubled = false;
    heroes.forEach(function (h) {
      if (statusOf(h.agent) === 'Error') troubled = true;
    });
    var mirrors = mirrorAgents();
    var items = [
      { d: 7, f: function () { drawLibrary(env); } },
      { d: 7.3, f: function () { drawClockTower(env); } },
      { d: 10.5, f: function () { drawHall(env); } },
      { d: 18.0, f: function () { drawRookery(env); } },
      { d: 14.2, f: function () { drawGuild(env); } },
      { d: 15.55, f: function () { drawBoard(env); } },
      { d: 24.7, f: function () { drawForge(env, working); } },
      { d: 20.3, f: function () { drawInn(env); } },
      { d: 21.0, f: drawBench },
      { d: 8.4, f: function () { drawTreasury(env); } },
      { d: 10.55, f: drawCoins },
      { d: 18.2, f: function () { drawShrine(env, troubled); } },
      { d: 15.4, f: function () { drawFire(env); } },
      { d: 29.4, f: drawScarecrow },
      { d: 17.9, f: function () { drawStall(10.9, 6.9, ['#a32a2a', '#f3e6c4']); } },
      { d: 12.6, f: function () { drawStall(6.6, 6.0, ['#2f5d8a', '#f3e6c4']); } }
    ];
    [[4.2, 9.95], [7.0, 9.95], [10.0, 10.0], [12.95, 9.1], [6.1, 3.9]].forEach(function (l) {
      items.push({ d: l[0] + l[1], f: function () { drawLamp(l[0], l[1], env); } });
    });
    [[-0.9, 0.2], [2.1, -0.2], [0.7, 1.2]].forEach(function (lg, i) {
      var a = Math.PI * 0.55 + i * 2.1;
      var gx = FIRE[0] + Math.cos(a) * 1.55;
      var gy = FIRE[1] + Math.sin(a) * 1.55;
      items.push({ d: gx + gy - 0.2, f: function () { drawLog(gx, gy, lg[1]); } });
    });
    mirrors.forEach(function (agent, i) {
      items.push({ d: MIRRORS[i][0] + MIRRORS[i][1], f: function () { drawMirror(i, agent, env); } });
    });
    TREES.forEach(function (t) {
      items.push({ d: t.x + t.y, f: function () { drawTree(t); } });
    });
    heroes.forEach(function (h) {
      items.push({ d: h.x + h.y + 0.05, f: function () { drawHero(h, env); } });
    });
    items.sort(function (a, b) {
      return a.d - b.d;
    });
    items.forEach(function (i) {
      i.f();
    });
    drawRavens();
    drawLights(env);
    ctx.setTransform(view.dpr, 0, 0, view.dpr, 0, 0);
    drawClouds(env, true);
    drawLabels();
    // Hit boxes to screen coordinates.
    hits.forEach(function (h) {
      var a = toScreen(h.x0, h.y0);
      var b = toScreen(h.x1, h.y1);
      h.sx0 = a[0];
      h.sy0 = a[1];
      h.sx1 = b[0];
      h.sy1 = b[1];
    });
  }

  function resize() {
    var w = canvas.clientWidth;
    var h = canvas.clientHeight;
    var dpr = Math.min(2, window.devicePixelRatio || 1);
    view.w = w;
    view.h = h;
    view.dpr = dpr;
    canvas.width = Math.max(1, Math.round(w * dpr));
    canvas.height = Math.max(1, Math.round(h * dpr));
    var bw = BOX.x1 - BOX.x0;
    var bh = BOX.y1 - BOX.y0;
    view.scale = Math.min(w / bw, h / bh);
    view.ox = (w - bw * view.scale) / 2 - BOX.x0 * view.scale;
    view.oy = (h - bh * view.scale) / 2 - BOX.y0 * view.scale;
    terrain = null;
    render();
  }

  // ---------- tooltips and clicks ----------
  function money(value, currency) {
    try {
      return new Intl.NumberFormat(locale, { style: 'currency', currency: currency || 'USD', maximumFractionDigits: value < 1 ? 3 : 2 }).format(value);
    } catch (e) {
      return '$' + Number(value).toFixed(2);
    }
  }
  function count(value) {
    try {
      return new Intl.NumberFormat(locale, { notation: 'compact' }).format(value);
    } catch (e) {
      return String(value);
    }
  }
  function inTime(at) {
    var m = Math.round((at - Date.now()) / 60000);
    if (m <= 0) return 'now';
    if (m < 60) return 'in ' + m + ' min';
    var h = Math.round(m / 60);
    return h < 24 ? 'in ' + h + ' h' : 'in ' + Math.round(h / 24) + ' d';
  }
  function nameOf(id) {
    var h = heroes.get(id);
    return h ? h.agent.name : 'someone';
  }
  function heroesAt(place) {
    return Array.from(heroes.values()).filter(function (h) {
      return h.target === place && !h.path.length;
    }).map(function (h) {
      return h.agent.name;
    });
  }

  function describe(info) {
    var t = { title: '', sub: '', lines: [], hint: '', route: null };
    switch (info.kind) {
      case 'hero': {
        var a = info.hero.agent;
        t.title = a.name;
        t.sub = info.hero.look.cls.name + ' · ' + STATUS[statusOf(a)].label;
        if (a.activity) t.lines.push(a.activity);
        if (a.stats) t.lines.push((a.stats.runsToday || 0) + ' runs today · ' + count(a.stats.tokensToday || 0) + ' tokens');
        if ((a.delegatingTo || []).length) t.lines.push('Sent ravens to ' + a.delegatingTo.map(nameOf).join(', '));
        t.hint = 'Click to talk to ' + a.name;
        t.route = { to: 'agent', agent: a.id };
        break;
      }
      case 'library': {
        var bases = (data.knowledge && data.knowledge.bases) || [];
        t.title = 'The Great Library';
        t.sub = bases.length ? bases.length + ' tomes of knowledge' : 'The shelves wait for their first tome';
        bases.slice(0, 5).forEach(function (b) {
          t.lines.push(b.name + ' — ' + count(b.documents || 0) + ' scrolls');
        });
        var readers = heroesAt('library');
        if (readers.length) t.lines.push('Reading: ' + readers.join(', '));
        t.hint = 'Click to open knowledge';
        t.route = { to: 'knowledge' };
        break;
      }
      case 'clock': {
        var jobs = ((data.jobs && data.jobs.upcoming) || []).slice().sort(function (x, y) {
          return Date.parse(x.nextRunAt) - Date.parse(y.nextRunAt);
        });
        t.title = 'The Clock Tower';
        t.sub = jobs.length ? 'The bell rings before each job' : 'No jobs are scheduled';
        jobs.slice(0, 4).forEach(function (j) {
          t.lines.push(j.name + ' — ' + inTime(Date.parse(j.nextRunAt)) + (j.agentId ? ' (' + nameOf(j.agentId) + ')' : ''));
        });
        t.hint = 'Click to see the jobs';
        t.route = { to: 'jobs' };
        break;
      }
      case 'hall': {
        var m = mirrorAgents();
        t.title = "The Artificers' Hall";
        t.sub = m.length ? 'Each mirror shows an agent’s computer' : 'No agent has a computer yet';
        m.forEach(function (a) {
          t.lines.push(a.name + ' — ' + (a.screen === 'live' ? 'awake' : a.screen === 'asleep' ? 'asleep' : 'dark'));
        });
        break;
      }
      case 'mirror': {
        t.title = 'Mirror of ' + info.agent.name;
        t.sub = info.agent.screen === 'live' ? 'The computer is awake' : info.agent.screen === 'asleep' ? 'The computer sleeps' : 'The mirror is dark';
        t.hint = 'Click to look through it';
        t.route = { to: 'agent.computer', agent: info.agent.id };
        break;
      }
      case 'rookery': {
        var ds = activeDelegations();
        t.title = 'The Rookery';
        t.sub = ds.length ? ds.length + (ds.length === 1 ? ' raven in flight' : ' ravens in flight') : 'All ravens are home';
        ds.slice(0, 4).forEach(function (d) {
          t.lines.push(nameOf(d.fromAgentId) + ' → ' + nameOf(d.toAgentId) + ': ' + shortText(d.task, 40));
        });
        break;
      }
      case 'guild':
      case 'board': {
        var inbox = data.inbox || { count: 0, items: [] };
        t.title = 'The Guild Hall';
        t.sub = inbox.count ? inbox.count + (inbox.count === 1 ? ' quest needs you' : ' quests need you') : 'No quest waits for you';
        (inbox.items || []).slice(0, 4).forEach(function (i) {
          t.lines.push(nameOf(i.agentId) + ': ' + shortText(i.summary, 44));
        });
        t.hint = 'Click to open your inbox';
        t.route = { to: 'inbox' };
        break;
      }
      case 'forge': {
        var smiths = heroesAt('forge');
        t.title = 'The Forge';
        t.sub = smiths.length ? 'Hard at work: ' + smiths.join(', ') : 'The fire is banked';
        break;
      }
      case 'inn': {
        var sleepers = heroesAt('inn');
        t.title = 'The Lantern Inn';
        t.sub = sleepers.length ? 'Asleep (disabled): ' + sleepers.join(', ') : 'Every bed is empty';
        break;
      }
      case 'treasury': {
        var u = data.usage;
        t.title = 'The Treasury';
        if (u && u.today) {
          t.sub = 'Spent today: ' + money(u.today.cost, u.today.currency);
          t.lines.push(count(u.today.tokens || 0) + ' tokens today');
          if (u.week) t.lines.push('This week: ' + money(u.week.cost, u.week.currency) + ' · ' + count(u.week.tokens || 0) + ' tokens');
        } else t.sub = 'The ledger is empty';
        break;
      }
      case 'shrine': {
        var hurt = Array.from(heroes.values()).filter(function (h) {
          return statusOf(h.agent) === 'Error';
        });
        t.title = 'The Shrine of Mending';
        t.sub = hurt.length ? 'Something went wrong for ' + hurt.map(function (h) { return h.agent.name; }).join(', ') : 'All is well in the realm';
        if (hurt.length === 1) {
          t.hint = 'Click to help ' + hurt[0].agent.name;
          t.route = { to: 'agent', agent: hurt[0].agent.id };
        }
        break;
      }
      case 'fire': {
        var resting = heroesAt('fire');
        t.title = 'The Campfire';
        t.sub = resting.length ? 'Resting: ' + resting.join(', ') : 'Nobody is resting';
        break;
      }
    }
    return t;
  }

  function hitAt(x, y) {
    var best = null;
    hits.forEach(function (h) {
      if (x >= h.sx0 && x <= h.sx1 && y >= h.sy0 && y <= h.sy1 && (!best || h.depth >= best.depth)) best = h;
    });
    return best;
  }

  function showTip(hit, x, y) {
    if (!hit) {
      tip.hidden = true;
      canvas.classList.remove('pointing');
      return;
    }
    var t = describe(hit.info);
    var html = '<h3>' + esc(t.title) + '</h3>';
    if (t.sub) html += '<p class="sub">' + esc(t.sub) + '</p>';
    t.lines.forEach(function (l) {
      html += '<p>' + esc(l) + '</p>';
    });
    if (t.hint) html += '<p class="hint">' + esc(t.hint) + '</p>';
    tip.innerHTML = html;
    tip.hidden = false;
    var w = tip.offsetWidth;
    var h = tip.offsetHeight;
    tip.style.left = Math.max(6, Math.min(view.w - w - 6, x + 14)) + 'px';
    tip.style.top = Math.max(6, Math.min(view.h - h - 6, y + 14)) + 'px';
    canvas.classList.toggle('pointing', !!t.route);
  }

  canvas.addEventListener('mousemove', function (e) {
    pointer = [e.offsetX, e.offsetY];
    hover = hitAt(e.offsetX, e.offsetY);
    showTip(hover, e.offsetX, e.offsetY);
    if (still || !visible) render();
  });
  canvas.addEventListener('mouseleave', function () {
    pointer = null;
    hover = null;
    showTip(null);
    if (still || !visible) render();
  });
  canvas.addEventListener('click', function (e) {
    var hit = hitAt(e.offsetX, e.offsetY);
    if (!hit) return;
    var t = describe(hit.info);
    if (t.route) otomo.intent('navigate', t.route).catch(function () {});
  });

  // ---------- loop ----------
  function frame(now) {
    requestAnimationFrame(frame);
    if (still || !visible) {
      lastFrame = now;
      return;
    }
    var dt = Math.min(0.1, (now - lastFrame) / 1000);
    // About 30 frames a second is enough for the village.
    if (dt < 1 / 32) return;
    lastFrame = now;
    clock += dt;
    update(dt);
    render();
    if (pointer && hover) showTip(hitAt(pointer[0], pointer[1]), pointer[0], pointer[1]);
  }

  function summary() {
    var parts = [];
    heroes.forEach(function (h) {
      parts.push(h.agent.name + ': ' + STATUS[statusOf(h.agent)].label);
    });
    canvas.setAttribute('aria-label', 'The realm map. ' + (parts.length ? parts.join('; ') + '.' : 'No heroes yet.'));
  }

  function applyData(next) {
    Object.keys(next || {}).forEach(function (scope) {
      if (next[scope] !== undefined && next[scope] !== null) data[scope] = next[scope];
    });
    syncHeroes();
    summary();
    render();
  }

  otomo.on('init', function (init) {
    options = Object.assign({ sky: 'auto', names: true }, init.options || {});
    still = !!init.reducedMotion;
    locale = init.locale || 'en';
    resize();
    applyData(init.data);
  });
  otomo.on('data', function (change) {
    var next = {};
    next[change.scope] = change.value;
    applyData(next);
  });
  otomo.on('visibility', function (v) {
    visible = v.visible;
  });
  new ResizeObserver(resize).observe(canvas);
  // The sky and the clock change slowly: a still realm redraws once a minute.
  setInterval(function () {
    if (still && visible) render();
  }, 60000);
  requestAnimationFrame(function (now) {
    lastFrame = now;
    requestAnimationFrame(frame);
  });
  otomo.ready();
})();
