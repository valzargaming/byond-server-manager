'use strict';
// Live WebGL 2 BYOND map renderer for the BSM operator panel.
// Adapted from Civ13 tools/discord_activity (scene.js, paint.js, ingame-render.js),
// extended with dynamic radius (5x5, 9x9, 15x15) and smooth drag-pan offsets.
(function () {
  var TILE = 32;
  var FLOAT_PLANE = -32767, RESET_COLOR = 2, RESET_TRANSFORM = 8, KEEP_TOGETHER = 32;
  var STEP_MS = 60, LEAVE_MS = 400;
  var BLENDS = { 0: 1, 1: 1, 2: 2, 3: 3, 4: 4, 5: 5 };
  var IDENTITY = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0];
  var SHEET = 1024, GAP = 1, FLOATS = 32, MOST = 12000;

  function colorMatrix(color) {
    if (color == null || color === '') return null;
    if (typeof color === 'string') {
      var m = /^#([0-9a-f]{6})([0-9a-f]{2})?$/i.exec(color) || /^#([0-9a-f]{3})$/i.exec(color);
      if (!m) return null;
      var hex = m[1].length === 3 ? m[1][0] + m[1][0] + m[1][1] + m[1][1] + m[1][2] + m[1][2] : m[1];
      var n = parseInt(hex, 16), a = m[2] ? parseInt(m[2], 16) / 255 : 1;
      return [((n >> 16) & 255) / 255, 0, 0, 0, 0, ((n >> 8) & 255) / 255, 0, 0, 0, 0, (n & 255) / 255, 0, 0, 0, 0, a, 0, 0, 0, 0];
    }
    if (!Array.isArray(color)) return null;
    var out = IDENTITY.slice(), i, j, k;
    if (color.length === 9 || color.length === 12) {
      for (i = 0; i < 3; i++) for (j = 0; j < 3; j++) out[i * 4 + j] = Number(color[i * 3 + j]) || 0;
      if (color.length === 12) for (j = 0; j < 3; j++) out[16 + j] = Number(color[9 + j]) || 0;
      return out;
    }
    if (color.length === 16 || color.length === 20) {
      for (k = 0; k < color.length; k++) out[k] = Number(color[k]) || 0;
      return out;
    }
    return null;
  }

  function alphaMatrix(alpha, color) {
    if (alpha === 255 || alpha == null || (Array.isArray(color) && color.length >= 16)) return null;
    return [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, alpha / 255, 0, 0, 0, 0];
  }

  function composeMatrix(first, second) {
    if (!first) return second;
    if (!second) return first;
    var out = new Array(20), i, j, k, s;
    for (i = 0; i < 4; i++) {
      for (j = 0; j < 4; j++) {
        s = 0;
        for (k = 0; k < 4; k++) s += first[i * 4 + k] * second[k * 4 + j];
        out[i * 4 + j] = s;
      }
    }
    for (j = 0; j < 4; j++) {
      s = second[16 + j];
      for (k = 0; k < 4; k++) s += first[16 + k] * second[k * 4 + j];
      out[16 + j] = s;
    }
    return out;
  }

  function maptextLines(markup) {
    var text = String(markup == null ? '' : markup);
    var hex = /color\s*:\s*#([0-9a-f]{6})/i.exec(text);
    var color = hex ? [parseInt(hex[1].slice(0, 2), 16) / 255, parseInt(hex[1].slice(2, 4), 16) / 255, parseInt(hex[1].slice(4, 6), 16) / 255] : [1, 1, 1];
    var plain = text.replace(/<br\s*\/?>/gi, '\n').replace(/<[^>]*>/g, '')
      .replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&amp;/g, '&');
    var al = /text-align\s*:\s*(center|right)/i.exec(text);
    var va = /vertical-align\s*:\s*(middle|bottom)/i.exec(text);
    return { lines: plain.split('\n'), color: color, align: al ? al[1].toLowerCase() : 'left', valign: va ? va[1].toLowerCase() : 'top' };
  }

  function chain(i, o) {
    return [
      o[0] * i[0] + o[1] * i[3], o[0] * i[1] + o[1] * i[4], o[0] * i[2] + o[1] * i[5] + o[2],
      o[3] * i[0] + o[4] * i[3], o[3] * i[1] + o[4] * i[4], o[3] * i[2] + o[4] * i[5] + o[5]
    ];
  }

  function Place(x, y) {
    this.x = this.fromX = x;
    this.y = this.fromY = y;
    this.start = 0;
    this.ms = 0;
  }
  Place.prototype.at = function (now) {
    var t = this.ms ? Math.min(1, (now - this.start) / this.ms) : 1;
    return [this.fromX + (this.x - this.fromX) * t, this.fromY + (this.y - this.fromY) * t];
  };
  Place.prototype.go = function (x, y, now, ms) {
    if (x === this.x && y === this.y) return;
    var seen = this.at(now), near = Math.max(Math.abs(x - this.x), Math.abs(y - this.y)) <= TILE * 1.5;
    this.fromX = near ? seen[0] : x;
    this.fromY = near ? seen[1] : y;
    this.x = x; this.y = y; this.start = now; this.ms = near ? ms : 0;
  };
  Place.prototype.moving = function (now) {
    return this.ms > 0 && now - this.start < this.ms;
  };

  function unpack(sprite) {
    sprite.pixels = (sprite.pictures || []).map(function (text) {
      var raw = window.atob(text), bytes = new Uint8Array(raw.length);
      for (var i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
      return bytes;
    });
    sprite.pictures = null;
  }

  function pictureAt(sprite, dir, now) {
    var steps = sprite.dirs[dir] || sprite.dirs[2] || sprite.dirs[Object.keys(sprite.dirs)[0]];
    if (!steps || steps.length < 2) return steps ? steps[0] : 0;
    if (!sprite.length) {
      var sum = 0;
      for (var j = 0; j < sprite.delays.length; j++) sum += sprite.delays[j];
      sprite.length = sum || 100;
    }
    var t = now - (sprite.since || 0);
    if (sprite.loop && t >= sprite.length * sprite.loop) return steps[steps.length - 1];
    t = t % sprite.length;
    if (t < 0) t += sprite.length;
    for (var i = 0; i < steps.length; i++) {
      t -= sprite.delays[i] || 100;
      if (t < 0) return steps[i];
    }
    return steps[steps.length - 1];
  }

  function LiveScene() {
    this.clear();
  }
  LiveScene.prototype.clear = function () {
    this.sprites = new Map();
    this.appearances = [];
    this.trees = [];
    this.cells = new Map();
    this.places = new Map();
    this.masters = new Map();
    this.camera = null;
    this.center = null;
    this.z = 0;
    this.radius = 7;
    this.tiles = 15;
    this.view = 15 * TILE;
    this.worldSize = null;
    this.panX = 0;
    this.panY = 0;
    this.see = 25;
    this.draws = null;
  };
  LiveScene.prototype.apply = function (frame, now) {
    if (frame.reset) {
      var seen = this.camera, px = this.panX, py = this.panY;
      this.clear();
      this.camera = seen;
      this.panX = px; this.panY = py;
    }
    var sprites = frame.sprites || [];
    for (var s = 0; s < sprites.length; s++) {
      sprites[s].since = now;
      this.sprites.set(sprites[s].icon + '\n' + sprites[s].state, sprites[s]);
    }
    var apps = frame.appearances || [];
    for (var a = 0; a < apps.length; a++) this.appearances.push(apps[a]);
    if (typeof frame.radius === 'number' && frame.radius >= 1 && frame.radius <= 7) {
      this.radius = frame.radius;
      this.tiles = frame.radius * 2 + 1;
      this.view = this.tiles * TILE;
    }
    if (Array.isArray(frame.world_size) && frame.world_size.length === 3) this.worldSize = frame.world_size;
    var reg = frame.region || [1, 1, 15, 15, 1];
    var x1 = reg[0], y1 = reg[1], x2 = reg[2], y2 = reg[3], z = reg[4];
    var cx = frame.center ? frame.center[0] : Math.floor((x1 + x2) / 2);
    var cy = frame.center ? frame.center[1] : Math.floor((y1 + y2) / 2);
    var moved = this.z === z && this.center;
    if (this.z !== z) this.cells.clear();
    this.z = z;
    this.region = reg;
    if (!frame.delta) this.cells.clear();
    var gone = frame.gone || [];
    for (var g = 0; g < gone.length; g++) {
      var cell = this.cells.get(gone[g]);
      if (cell && (cell.row[0] < x1 || cell.row[1] < y1 || cell.row[0] > x2 || cell.row[1] > y2)) {
        if (cell.left === undefined) cell.left = now;
      } else {
        this.cells.delete(gone[g]);
      }
    }
    var glide = 0, cells = frame.cells || [];
    for (var c = 0; c < cells.length; c++) {
      var row = cells[c];
      var tx = row[0], ty = row[1];
      this.cells.set(tx + ',' + ty, { row: row, left: undefined });
      for (var i = 4; i < row.length; i += 5) {
        var id = row[i + 3], mx = tx * TILE + row[i + 1], my = ty * TILE + row[i + 2];
        var ms = (row[i + 4] || 0) * 100 || STEP_MS;
        if (!id) continue;
        if (id === frame.me) glide = ms;
        var place = this.places.get(id);
        if (place) place.go(mx, my, now, ms);
        else this.places.set(id, new Place(mx, my));
      }
    }
    var left = cx * TILE, bottom = cy * TILE;
    if (moved && this.camera) this.camera.go(left, bottom, now, glide || STEP_MS);
    else this.camera = new Place(left, bottom);
    this.center = [cx, cy];
    this.masters = new Map();
    var pms = frame.plane_masters || [];
    this.see = typeof frame.see_invisible === 'number' ? frame.see_invisible : 25;
    for (var p = 0; p < pms.length; p++) {
      var ma = this.appearances[pms[p].appearance - 1];
      if (ma && (ma.invisibility || 0) <= this.see) {
        this.masters.set(ma.plane, {
          matrix: composeMatrix(colorMatrix(ma.color), alphaMatrix(ma.alpha, ma.color)),
          blend: BLENDS[ma.blend_mode || 1] || 1
        });
      }
    }
    if (this.places.size > 4000) this.forget();
    this.draws = null;
  };
  LiveScene.prototype.forget = function () {
    var seen = new Set();
    this.cells.forEach(function (entry) {
      var row = entry.row;
      for (var i = 7; i < row.length; i += 5) seen.add(row[i]);
    });
    this.places.forEach(function (_, id) { if (!seen.has(id)) this.places.delete(id); }, this);
  };
  LiveScene.prototype.tree = function (id) {
    if (this.trees[id]) return this.trees[id];
    var out = [], self = this;
    function walk(number, parent) {
      var a = self.appearances[number - 1];
      if (!a) return;
      var flags = a.appearance_flags || 0;
      var plane = parent && a.plane === FLOAT_PLANE ? parent.plane : a.plane;
      var layer = parent && a.layer < 0 ? parent.layer : a.layer;
      var own = composeMatrix(colorMatrix(a.color), alphaMatrix(a.alpha, a.color));
      var ox = (a.pixel_x || 0) + (a.pixel_w || 0), oy = (a.pixel_y || 0) + (a.pixel_z || 0);
      var sprite = a.icon ? self.sprites.get(a.icon + '\n' + (a.icon_state || '')) : null;
      var w = sprite ? sprite.width : TILE, h = sprite ? sprite.height : TILE, t = a.transform;
      var local = t
        ? [t[0], t[1], w / 2 + ox + t[2] - t[0] * w / 2 - t[1] * h / 2, t[3], t[4], h / 2 + oy + t[5] - t[3] * w / 2 - t[4] * h / 2]
        : [1, 0, ox, 0, 1, oy];
      var above = !parent ? [1, 0, 0, 0, 1, 0] : (flags & RESET_TRANSFORM) ? [1, 0, parent.flatX, 0, 1, parent.flatY] : parent.affine;
      var node = {
        plane: plane, layer: layer,
        dir: parent && (a.dir == null || a.dir === 2) ? parent.dir : (a.dir != null ? a.dir : 2),
        matrix: parent && !(flags & RESET_COLOR) ? composeMatrix(own, parent.matrix) : own,
        affine: chain(local, above),
        flatX: (parent ? parent.flatX : 0) + ox,
        flatY: (parent ? parent.flatY : 0) + oy,
        blend: a.blend_mode ? (BLENDS[a.blend_mode] || 1) : (parent ? parent.blend : 1),
        group: parent ? parent.group : null
      };
      var overs = a.overlays || [], unders = a.underlays || [];
      if (!node.group && (flags & KEEP_TOGETHER) && (overs.length || unders.length)) {
        node.group = { plane: plane, layer: layer, blend: node.blend, inset: false };
      }
      var i;
      for (i = 0; i < unders.length; i++) walk(unders[i], node);
      if (sprite) {
        if (node.group && node.blend === 5) node.group.inset = true;
        out.push({
          plane: node.plane, layer: node.layer, dir: node.dir, matrix: node.matrix, affine: node.affine,
          blend: node.blend, group: node.group, sprite: sprite, width: w, height: h
        });
      }
      if (typeof a.maptext_text === 'string' && a.maptext_text) {
        var bw = a.maptext_width || TILE, bh = a.maptext_height || TILE;
        out.push({
          plane: node.plane, layer: node.layer, dir: node.dir, matrix: node.matrix,
          affine: chain([1, 0, a.maptext_x || 0, 0, 1, a.maptext_y || 0], node.affine),
          blend: node.blend, group: node.group, text: a.maptext_text, width: bw, height: bh
        });
      }
      for (i = 0; i < overs.length; i++) walk(overs[i], node);
    }
    walk(id, null);
    for (var j = 0; j < out.length; j++) {
      var d = out[j];
      if (!d.group) continue;
      if (d.group.inset) { d.inner = d.layer; d.plane = d.group.plane; d.layer = d.group.layer; }
      else d.group = null;
    }
    this.trees[id] = out;
    return out;
  };
  LiveScene.prototype.list = function (now) {
    if (this.draws) return this.draws;
    var out = [], atom = 0, self = this;
    function add(id, x, y, rowY, place) {
      var a = self.appearances[id - 1];
      if (!a || (a.invisibility || 0) > self.see) return;
      var myAtom = atom++;
      var group = new Map();
      var list = self.tree(id);
      for (var i = 0; i < list.length; i++) {
        var draw = list[i], own = null;
        if (draw.group) {
          if (!group.has(draw.group)) group.set(draw.group, { blend: draw.group.blend });
          own = group.get(draw.group);
        }
        out.push({ draw: draw, place: place, x: x, y: y, row: rowY, atom: myAtom, group: own, seq: out.length });
      }
    }
    this.cells.forEach(function (entry, key) {
      if (entry.left !== undefined && now - entry.left > LEAVE_MS) { self.cells.delete(key); return; }
      var row = entry.row, x = row[0], y = row[1];
      add(row[2], x * TILE, y * TILE, y, null);
      add(row[3], x * TILE, y * TILE, y, null);
      for (var i = 4; i < row.length; i += 5) {
        var place = self.places.get(row[i + 3]) || null;
        add(row[i], place ? 0 : x * TILE + row[i + 1], place ? 0 : y * TILE + row[i + 2], y, place);
      }
    });
    out.sort(function (p, q) {
      return p.draw.plane - q.draw.plane || p.draw.layer - q.draw.layer || q.row - p.row
        || p.atom - q.atom || (p.draw.inner || 0) - (q.draw.inner || 0) || p.seq - q.seq;
    });
    this.draws = out;
    return out;
  };
  LiveScene.prototype.corner = function (now) {
    var cam = this.camera ? this.camera.at(now) : [0, 0];
    var half = ((this.tiles - 1) / 2) * TILE;
    return [cam[0] - half - this.panX, cam[1] - half - this.panY];
  };
  LiveScene.prototype.spot = function (item, corner, now) {
    var pos = item.place ? item.place.at(now) : [0, 0];
    return [pos[0] + item.x - corner[0], pos[1] + item.y - corner[1]];
  };
  LiveScene.prototype.moving = function (now) {
    if (this.camera && this.camera.moving(now)) return true;
    var found = false;
    this.places.forEach(function (p) { if (p.moving(now)) found = true; });
    if (found) return true;
    var items = this.list(now);
    for (var i = 0; i < items.length; i++) {
      if (items[i].draw.sprite && items[i].draw.sprite.delays && items[i].draw.sprite.delays.length > 1) return true;
    }
    return false;
  };
  LiveScene.prototype.tileAt = function (px, py, now) {
    var c = this.corner(now);
    return [Math.floor((px + c[0]) / TILE), Math.floor((py + c[1]) / TILE)];
  };

  var SHAPES = '#version 300 es\n' +
    'layout(location=0) in vec4 a; layout(location=1) in vec4 b; layout(location=2) in vec4 uv;\n' +
    'layout(location=3) in vec4 r; layout(location=4) in vec4 g; layout(location=5) in vec4 bl; layout(location=6) in vec4 al; layout(location=7) in vec4 plus;\n' +
    'uniform float view;\n' +
    'out vec3 at; flat out vec4 mr, mg, mb, ma, mp;\n' +
    'void main() {\n' +
    '  vec2 corner = vec2(gl_VertexID & 1, gl_VertexID >> 1), size = b.zw;\n' +
    '  vec2 p = corner * size, q = vec2(a.x * p.x + a.y * p.y + b.x, a.z * p.x + a.w * p.y + b.y);\n' +
    '  gl_Position = vec4(q / view * 2. - 1., 0, 1);\n' +
    '  at = vec3((uv.xy + vec2(corner.x, 1. - corner.y) * size) / ' + SHEET + '., uv.z);\n' +
    '  mr = r; mg = g; mb = bl; ma = al; mp = plus;\n' +
    '}';
  var COLOURS = '#version 300 es\n' +
    'precision highp float; precision highp sampler2DArray;\n' +
    'in vec3 at; flat in vec4 mr, mg, mb, ma, mp;\n' +
    'uniform sampler2DArray sheets;\n' +
    'out vec4 to;\n' +
    'void main() {\n' +
    '  vec4 c = texture(sheets, at);\n' +
    '  if (c.a == 0.) discard;\n' +
    '  c = clamp(c.r * mr + c.g * mg + c.b * mb + c.a * ma + mp, 0., 1.);\n' +
    '  to = vec4(c.rgb * c.a, c.a);\n' +
    '}';
  var WHOLE = '#version 300 es\n' +
    'out vec2 at;\n' +
    'void main() { at = vec2(gl_VertexID & 1, gl_VertexID >> 1); gl_Position = vec4(at * 2. - 1., 0, 1); }';
  var LAYER = '#version 300 es\n' +
    'precision highp float;\n' +
    'in vec2 at; uniform sampler2D plane; uniform vec4 m[5];\n' +
    'out vec4 to;\n' +
    'void main() {\n' +
    '  vec4 c = texture(plane, at);\n' +
    '  if (c.a > 0.) c.rgb /= c.a;\n' +
    '  c = clamp(c.r * m[0] + c.g * m[1] + c.b * m[2] + c.a * m[3] + m[4], 0., 1.);\n' +
    '  to = vec4(c.rgb * c.a, c.a);\n' +
    '}';

  function LivePainter(canvas) {
    var gl = this.gl = canvas.getContext('webgl2', { alpha: false, antialias: false, preserveDrawingBuffer: false });
    if (!gl) throw new Error('WebGL 2 is not available in this browser.');
    this.canvas = canvas;
    this.lost = false;
    var self = this;
    canvas.addEventListener('webglcontextlost', function (e) { e.preventDefault(); self.lost = true; });
    canvas.addEventListener('webglcontextrestored', function () { self.start(); self.lost = false; if (self.onRestored) self.onRestored(); });
    this.start();
  }
  LivePainter.prototype.program = function (vertex, fragment) {
    var gl = this.gl, prog = gl.createProgram();
    var parts = [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]];
    for (var i = 0; i < parts.length; i++) {
      var shader = gl.createShader(parts[i][0]);
      gl.shaderSource(shader, parts[i][1]);
      gl.compileShader(shader);
      if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS) && !gl.isContextLost()) {
        throw new Error(gl.getShaderInfoLog(shader) || 'shader compile failed');
      }
      gl.attachShader(prog, shader);
    }
    gl.linkProgram(prog);
    return prog;
  };
  LivePainter.prototype.start = function () {
    var gl = this.gl;
    this.shapes = this.program(SHAPES, COLOURS);
    this.layer = this.program(WHOLE, LAYER);
    this.uView = gl.getUniformLocation(this.shapes, 'view');
    this.uMatrix = gl.getUniformLocation(this.layer, 'm');
    this.data = new Float32Array(MOST * FLOATS);
    this.buffer = gl.createBuffer();
    this.quads = gl.createVertexArray();
    gl.bindVertexArray(this.quads);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.buffer);
    gl.bufferData(gl.ARRAY_BUFFER, this.data.byteLength, gl.DYNAMIC_DRAW);
    for (var i = 0; i < 8; i++) { gl.enableVertexAttribArray(i); gl.vertexAttribDivisor(i, 1); }
    this.empty = gl.createVertexArray();
    this.surfaces = [];
    this.sheets = null;
    this.depth = 0;
    this.clear();
  };
  LivePainter.prototype.clear = function () {
    this.kept = [];
    this.shelves = [];
    this.used = 0;
    this.floor = SHEET;
    this.texts = new Map();
    if (!this.depth) this.grow(8);
  };
  LivePainter.prototype.grow = function (depth) {
    var gl = this.gl;
    if (this.sheets) gl.deleteTexture(this.sheets);
    this.sheets = gl.createTexture();
    this.depth = depth;
    gl.bindTexture(gl.TEXTURE_2D_ARRAY, this.sheets);
    gl.texStorage3D(gl.TEXTURE_2D_ARRAY, 1, gl.RGBA8, SHEET, SHEET, depth);
    gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
    gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
    for (var i = 0; i < this.kept.length; i++) this.send(this.kept[i]);
  };
  LivePainter.prototype.send = function (row) {
    var gl = this.gl;
    gl.bindTexture(gl.TEXTURE_2D_ARRAY, this.sheets);
    gl.texSubImage3D(gl.TEXTURE_2D_ARRAY, 0, row[1], row[2], row[0], row[3], row[4], 1, gl.RGBA, gl.UNSIGNED_BYTE, row[5]);
  };
  LivePainter.prototype.put = function (width, height, pixels) {
    if (width > SHEET || height > SHEET) return null;
    var shelf = null;
    for (var i = 0; i < this.shelves.length; i++) {
      var s = this.shelves[i];
      if (s[2] >= height && s[2] <= height * 1.5 && s[3] + width <= SHEET) { shelf = s; break; }
    }
    if (!shelf) {
      if (this.floor + height > SHEET) {
        this.used++;
        this.floor = 0;
        if (this.used > this.depth) this.grow(this.depth * 2);
      }
      shelf = [this.used - 1, this.floor, height, 0];
      this.shelves.push(shelf);
      this.floor += height + GAP;
    }
    var row = [shelf[0], shelf[3], shelf[1], width, height, pixels];
    shelf[3] += width + GAP;
    this.kept.push(row);
    this.send(row);
    return [row[1], row[2], row[0]];
  };
  LivePainter.prototype.add = function (sprite) {
    var self = this;
    sprite.spots = (sprite.pixels || []).map(function (px) { return self.put(sprite.width, sprite.height, px); });
  };
  LivePainter.prototype.textSpot = function (draw) {
    var key = draw.width + 'x' + draw.height + '\n' + draw.text;
    if (this.texts.has(key)) return this.texts.get(key);
    var parsed = maptextLines(draw.text);
    var pxMatch = /font-size\s*:\s*(\d+)/i.exec(draw.text);
    var size = Math.max(8, Math.min(24, (pxMatch ? Number(pxMatch[1]) : 8) + 1));
    var step = size + 1, w = Math.min(SHEET, Math.max(1, draw.width)), h = Math.min(SHEET, Math.max(1, draw.height));
    var c = typeof OffscreenCanvas === 'function' ? new OffscreenCanvas(w, h) : document.createElement('canvas');
    c.width = w; c.height = h;
    var g = c.getContext('2d', { willReadFrequently: true });
    g.font = size + 'px "Segoe UI", Verdana, sans-serif';
    g.textBaseline = 'top';
    g.textAlign = parsed.align;
    g.lineJoin = 'round';
    g.lineWidth = 2;
    g.strokeStyle = '#000';
    g.fillStyle = 'rgb(' + Math.round(parsed.color[0] * 255) + ',' + Math.round(parsed.color[1] * 255) + ',' + Math.round(parsed.color[2] * 255) + ')';
    var x = parsed.align === 'right' ? w - 1 : parsed.align === 'center' ? w / 2 : 1;
    var tall = parsed.lines.length * step;
    var y = parsed.valign === 'bottom' ? h - tall : parsed.valign === 'middle' ? (h - tall) / 2 : 0;
    for (var i = 0; i < parsed.lines.length; i++) {
      g.strokeText(parsed.lines[i], x, y);
      g.fillText(parsed.lines[i], x, y);
      y += step;
    }
    var spot = this.put(w, h, new Uint8Array(g.getImageData(0, 0, w, h).data.buffer));
    this.texts.set(key, spot);
    return spot;
  };
  LivePainter.prototype.surface = function (n) {
    var gl = this.gl, size = this.canvas.width, s = this.surfaces[n];
    if (s && s.size === size) return s;
    if (s) { gl.deleteTexture(s.texture); gl.deleteFramebuffer(s.frame); }
    s = this.surfaces[n] = { size: size, texture: gl.createTexture(), frame: gl.createFramebuffer() };
    gl.bindTexture(gl.TEXTURE_2D, s.texture);
    gl.texStorage2D(gl.TEXTURE_2D, 1, gl.RGBA8, size, size);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
    gl.bindFramebuffer(gl.FRAMEBUFFER, s.frame);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, s.texture, 0);
    return s;
  };
  LivePainter.prototype.onto = function (surface, empty) {
    var gl = this.gl;
    gl.bindFramebuffer(gl.FRAMEBUFFER, surface ? surface.frame : null);
    if (empty) { gl.clearColor(0, 0, 0, surface ? 0 : 1); gl.clear(gl.COLOR_BUFFER_BIT); }
  };
  LivePainter.prototype.blend = function (mode) {
    var gl = this.gl;
    gl.blendEquationSeparate(mode === 3 ? gl.FUNC_REVERSE_SUBTRACT : gl.FUNC_ADD, gl.FUNC_ADD);
    var from = mode === 2 || mode === 3 ? gl.ONE : mode === 4 ? gl.DST_COLOR : mode === 5 ? gl.DST_ALPHA : gl.ONE;
    var to = mode === 2 || mode === 3 ? gl.ONE : gl.ONE_MINUS_SRC_ALPHA;
    gl.blendFuncSeparate(from, to, mode === 5 ? gl.DST_ALPHA : gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
  };
  LivePainter.prototype.lay = function (surface, target, matrix, mode) {
    var gl = this.gl;
    this.onto(target, false);
    gl.useProgram(this.layer);
    gl.bindVertexArray(this.empty);
    gl.bindTexture(gl.TEXTURE_2D, surface.texture);
    gl.uniform4fv(this.uMatrix, matrix || IDENTITY);
    this.blend(mode);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
  };
  LivePainter.prototype.paint = function (scene, now, size) {
    if (this.lost) return;
    var gl = this.gl, canvas = this.canvas, data = this.data, view = scene.view;
    if (canvas.width !== size || canvas.height !== size) { canvas.width = canvas.height = size; }
    gl.viewport(0, 0, size, size);
    gl.enable(gl.BLEND);
    var fine = size / view;
    function snap(v) { return Math.round(v * fine) / fine; }
    var rawCorner = scene.corner(now), corner = [snap(rawCorner[0]), snap(rawCorner[1])];
    var list = scene.list(now), runs = [], n = 0, run = null;
    for (var idx = 0; idx < list.length; idx++) {
      var item = list[idx], draw = item.draw;
      var spot = draw.text ? this.textSpot(draw) : (draw.sprite && draw.sprite.spots ? draw.sprite.spots[pictureAt(draw.sprite, draw.dir, now)] : null);
      if (!spot || n === MOST) continue;
      var pos = scene.spot(item, corner, now), af = draw.affine, m = draw.matrix || IDENTITY, o = n * FLOATS;
      var left = snap(pos[0] + af[2]), low = snap(pos[1] + af[5]), reach = draw.width + draw.height;
      if (left > view + reach || low > view + reach || left < -2 * reach || low < -2 * reach) continue;
      data[o] = af[0]; data[o + 1] = af[1]; data[o + 2] = af[3]; data[o + 3] = af[4];
      data[o + 4] = left; data[o + 5] = low; data[o + 6] = draw.width; data[o + 7] = draw.height;
      data[o + 8] = spot[0]; data[o + 9] = spot[1]; data[o + 10] = spot[2]; data[o + 11] = 0;
      for (var k = 0; k < 20; k++) data[o + 12 + k] = m[k];
      if (!run || run.plane !== draw.plane || run.blend !== draw.blend || run.group !== item.group) {
        run = { plane: draw.plane, blend: draw.blend, group: item.group, from: n, count: 0 };
        runs.push(run);
      }
      run.count++;
      n++;
    }
    gl.bindBuffer(gl.ARRAY_BUFFER, this.buffer);
    gl.bufferSubData(gl.ARRAY_BUFFER, 0, data.subarray(0, n * FLOATS));
    this.onto(null, true);
    var plane = null, master = null, group = null, self = this;
    function base() { return master ? self.surface(0) : null; }
    function endGroup() { if (group) self.lay(self.surface(1), base(), null, group.blend); group = null; }
    function endPlane() { endGroup(); if (master) self.lay(self.surface(0), null, master.matrix, master.blend); master = null; }
    for (var r = 0; r < runs.length; r++) {
      var cur = runs[r];
      if (cur.plane !== plane) {
        endPlane();
        plane = cur.plane;
        master = scene.masters.get(plane) || null;
        if (master) this.onto(this.surface(0), true);
      }
      if (cur.group !== group) {
        endGroup();
        group = cur.group;
        if (group) this.onto(this.surface(1), true);
      }
      this.onto(group ? this.surface(1) : base(), false);
      gl.useProgram(this.shapes);
      gl.uniform1f(this.uView, view);
      gl.bindVertexArray(this.quads);
      gl.bindBuffer(gl.ARRAY_BUFFER, this.buffer);
      for (var attr = 0; attr < 8; attr++) gl.vertexAttribPointer(attr, 4, gl.FLOAT, false, FLOATS * 4, cur.from * FLOATS * 4 + attr * 16);
      gl.bindTexture(gl.TEXTURE_2D_ARRAY, this.sheets);
      this.blend(cur.blend);
      gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, cur.count);
    }
    endPlane();
  };

  window.Civ13LiveMap = {
    TILE: TILE,
    LiveScene: LiveScene,
    LivePainter: LivePainter,
    unpack: unpack
  };
})();
