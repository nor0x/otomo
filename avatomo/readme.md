# avatomo

Reproducible, blobby, living SVG avatars.

- **reproducible**: the same seed always gives the same avatar (like [dicebear](https://github.com/dicebear/dicebear))
- **svg**: plain SVG, no canvas, no dependencies, one ~45 KB unminified file
- **blobby, friendly bot design**: soft liquid body, matte 3D shading with darker edges, simple faces
- **varied silhouettes**: seven shape families (round, gumdrop, bean, tall, boxy, peak, lumpy), each varied further by the seed
- **hair & accessories**: 20 hair styles (tuft, curl, spikes, messy, bedhead, flame, wavy, bun, ponytail, space buns, pigtails, mohawk, quiff, afro, fringe, side part, bowl, buzz, bob, long) in five hair tones, plus an antenna or ears. The upward styles (messy, bedhead, flame, wavy) get a different strand layout for every seed
- **colorful**: curated hues so every seed looks good
- **alive**: breathes, blinks, wobbles, follows the cursor with its face, and reacts to events

Open `index.html` through any static server for the playground, e.g. from the repository root:

```bash
python3 -m http.server 5178 --bind 127.0.0.1 --directory avatomo
```

## In otomo

avatomo lives in the otomo repository, and the web UI imports `avatomo.js` from this folder (D74), through
`web/src/lib/avatars/avatomo.ts` only. A change here is a change to the app: run

```bash
npm --prefix web test
```

The five-seed snapshot in `web/src/lib/avatars/avatomo.spec.ts` fails when a face changed. Every agent's face comes from
its seed, so a changed face is a changed identity and needs a new decision entry in `docs/decisions.md`. Keep
`avatomo.d.ts` in step with the API.

## Usage

```html
<script src="avatomo.js"></script>

<!-- drop-in custom element -->
<avatomo-face seed="ada" gaze="pointer" sleep-after="20000"></avatomo-face>

<!-- or from JS -->
<div id="avatar" style="width:160px;height:160px"></div>
<script>
  const bot = Avatomo.create('#avatar', { seed: 'ada', gaze: 'pointer' });
</script>
```

`avatomo.js` is UMD: a global `Avatomo` in the browser, `require('./avatomo.js')` in Node.

### Behaviours: `avatar.setState(name, target?)`

| state    | what it does                                                       |
| -------- | ------------------------------------------------------------------ |
| `idle`   | looks around, glances at the cursor now and then                   |
| `follow` | face and eyes track the mouse cursor                               |
| `stare`  | locks eyes on the viewer, or on `target` (Element, Avatar, `{x,y}`) |
| `alert`  | jumps, wide eyes, "!" mark, watches the cursor                     |
| `sleep`  | eyes closed, slow breathing, z's; a click wakes it briefly         |

### Moods: `avatar.setMood(name)` / `avatar.emote(name, ms)`

`neutral` `happy` `sad` `surprised` `alert` `sleep` `thinking` `love` `focused` `grumpy`

`emote` shows a mood briefly and then returns to the current one.

### Events (one-shot reactions): `avatar.react(name)`

`jump` `bounce` `squish` `shake` `nod` `wiggle` `tilt` `shiver` `blink`

### Gaze: `avatar.setGaze(target)`

`'wander'` · `'pointer'` · `'viewer'` · `'none'` · an `Element` · another `Avatar` · `{ x, y }` (client coords)

### Other API

```js
Avatomo.create(el, {
  seed: 'ada',          // any string
  mood: 'neutral',
  gaze: 'wander',
  interactive: true,    // hover blush, click = poke
  sleepAfter: 0,        // ms of user inactivity before it dozes off (0 = never)
  size: null,           // px, default: fill the element
  look: 'shaded',       // 'shaded' | 'flat' | 'mono' | 'outline' (see Looks below)
});

avatar.say('Hello!');     // move the mouth for roughly as long as the text takes
avatar.talk(true|false|ms);
avatar.poke();            // same as clicking: squish + giggle; poke 5× quickly and it gets grumpy
avatar.set({ seed, mood, gaze, sleepAfter, interactive });
avatar.setSeed('other');
avatar.setLook({ look: 'outline', color: '#1b3a8a' });
avatar.on('poke' | 'mood' | 'react' | 'state' | 'sleep' | 'wake', fn);
avatar.toSVG();           // static snapshot of the current mood
avatar.destroy();

Avatomo.toSVG('ada', { mood: 'happy', size: 256 }); // static SVG string, works without a DOM
Avatomo.toSVG('ada', { lookX: 0.5, ground: false }); // eyes to the right, no floor shadow
Avatomo.toDataURI('ada');                           // for <img src>
Avatomo.traits('ada');                              // the derived traits (colours, shape, face, hair, accessory, …)
```

### Looks

The same character can be drawn four ways. They work for `toSVG` and for live avatars.

| look | what you get |
|---|---|
| `shaded` | the default: soft gradient body with darker edges |
| `flat` | the same colours, no shading |
| `mono` | a one-colour silhouette in `color`. The face is cut out, so the background shows through; give `paper` to fill the face instead |
| `outline` | line art: `color` lines on a `paper` fill (default white) |

Add `line: '#000'` (and `lineWidth`) to any look for a cartoon outline, for example `{ look: 'flat', line: '#26222e' }`.

## Logo explorations

[`brand/otomo.html`](brand/otomo.html) builds about a hundred logo directions for an *otomo* wordmark in which every o is a live avatar:
typefaces, mono and line versions, 3D, layouts and small scenes, each exportable as SVG.

otomo's logo uses the characters of the **Ink** direction, with the o's drawn as line art and the t and m solid.
[`brand/logo.mjs`](brand/logo.mjs) rebuilds it without a browser, cropped and without a background, as
`brand/otomo-logo-ink.svg` (for light backgrounds) and `brand/otomo-logo-reversed.svg` (white, for dark ones). Each
outlined o is an SVG mask, so its inside is see-through and the lines behind its body stay hidden. The drawing itself is
[`brand/logo-svg.mjs`](brand/logo-svg.mjs), a DOM-free module the otomo app also uses: it draws the logo in the theme's
colour and with other faces (`randomLogoFaces`), which the app shows when its logo is clicked:

```bash
node avatomo/brand/logo.mjs            # outlined o's
node avatomo/brand/logo.mjs --solid    # solid o's with the faces cut out, as on the page
```

The app draws the ink file as a CSS mask in the theme's text color.

## How it stays reproducible

The seed is hashed (cyrb53) into a mulberry32 PRNG. Each trait group (color, shape, face,
accessory, motion) draws from its own stream (`seed + '/color'`, …), so adding new traits later
won't reshuffle existing avatars. Only the *base* avatar is deterministic. Live behaviour such as
blink timing and idle glances is random on purpose.

## Notes

- One shared `requestAnimationFrame` loop drives all avatars; off-screen avatars are skipped.
- No SVG filters, only gradients, so dozens of animated avatars stay cheap.
- Honors `prefers-reduced-motion` (no body wobble, smaller reactions).
