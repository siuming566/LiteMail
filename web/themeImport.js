import { unzipSync } from 'fflate'

const properties = {
  '--ui-font': 'font-family',
  '--ui-size': 'font-size',
  '--accent-color': 'color',
  '--title-bg': 'background',
  '--toolbar-bg': 'background',
  '--sidebar-bg': 'background',
  '--sidebar-art': 'background',
  '--primary-bg': 'background',
  '--primary-color': 'color',
  '--icon-color': 'color',
  '--footer-bg': 'background',
  '--heading-color': 'color',
  '--sidebar-image': 'background-image',
  '--panel-bg': 'background',
  '--list-bg': 'background',
  '--reader-bg': 'background',
  '--text-color': 'color',
  '--muted-color': 'color',
  '--border-color': 'border-color',
  '--selection-bg': 'background',
  '--hover-bg': 'background',
  '--unread-bg': 'background',
  '--read-color': 'color',
  '--read-weight': 'font-weight',
  '--unread-color': 'color',
  '--unread-weight': 'font-weight',
  '--unread-dot': 'color',
  '--flag-color': 'color',
  '--success-color': 'color',
  '--error-color': 'color',
  '--button-radius': 'border-radius',
  '--selection-shadow': 'box-shadow',
}

const types = {
  png: 'image/png',
  jpg: 'image/jpeg',
  jpeg: 'image/jpeg',
  webp: 'image/webp',
  gif: 'image/gif',
  avif: 'image/avif',
  woff2: 'font/woff2',
  woff: 'font/woff',
  ttf: 'font/ttf',
  otf: 'font/otf',
}
const maxBytes = 12 * 1024 * 1024
const functions =
  /^(url|format|var|calc|min|max|clamp|rgb|rgba|hsl|hsla|hwb|lab|lch|oklab|oklch|color|color-mix|light-dark|(?:repeating-)?(?:linear|radial|conic)-gradient)$/i

function base64(bytes) {
  let binary = ''
  for (let offset = 0; offset < bytes.length; offset += 8192) {
    binary += String.fromCharCode(...bytes.subarray(offset, offset + 8192))
  }
  return btoa(binary)
}

function resolveUrls(value, files, kind) {
  if (value.includes('\\')) throw Error('Use forward slashes in theme values.')
  const resolved = value.replace(
    /\burl\(\s*(?:"([^"]*)"|'([^']*)'|([^"'\s()]+))\s*\)/gi,
    (_, double, single, bare) => {
      const url = double ?? single ?? bare
      const embedded = url.match(
        /^data:([a-z0-9/-]+);base64,[a-z0-9+/]+={0,2}$/i,
      )
      if (
        embedded &&
        Object.values(types).includes(embedded[1]) &&
        embedded[1].startsWith(kind)
      ) {
        return 'url("' + url + '")'
      }
      const path = url.replace(/^\.\//, '')
      const type = types[path.split('.').at(-1).toLowerCase()]
      if (!type?.startsWith(kind) || !files || !Object.hasOwn(files, path)) {
        throw Error(
          'Bundle the referenced asset in the theme ZIP: ' + url.slice(0, 160),
        )
      }
      return 'url("data:' + type + ';base64,' + base64(files[path]) + '")'
    },
  )
  const tokens = resolved.replace(/"[^"]*"|'[^']*'/g, '')
  for (const [, name] of tokens.matchAll(/([\w-]+)\(/g)) {
    if (!functions.test(name)) throw Error('Unsupported CSS function: ' + name)
  }
  return resolved
}

export async function readTheme(file) {
  if (file.size > maxBytes) throw Error('Theme files can be up to 12 MB.')
  let css
  let files
  if (/\.zip$/i.test(file.name)) {
    let total = 0
    files = unzipSync(new Uint8Array(await file.arrayBuffer()), {
      filter(entry) {
        if (
          /[\\:]/.test(entry.name) ||
          entry.name.startsWith('/') ||
          entry.name
            .split('/')
            .some((part) => ['.', '..', '__proto__'].includes(part))
        ) {
          throw Error('Invalid path in theme ZIP.')
        }
        total += entry.originalSize
        if (total > maxBytes) throw Error('Unpacked theme can be up to 12 MB.')
        return (
          entry.name === 'theme.css' ||
          Object.hasOwn(types, entry.name.split('.').at(-1).toLowerCase())
        )
      },
    })
    if (!Object.hasOwn(files, 'theme.css'))
      throw Error('The ZIP needs a theme.css file at its root.')
    css = new TextDecoder().decode(files['theme.css'])
  } else if (/\.css$/i.test(file.name)) {
    css = await file.text()
  } else {
    throw Error('Choose a CSS or ZIP theme file.')
  }

  css = css.replace(/\/\*[\s\S]*?\*\//g, '')
  if (css.includes('\\') || /@(?!font-face\s*\{)/i.test(css)) {
    throw Error('Use :root settings and optional @font-face rules.')
  }
  const parsed = new CSSStyleSheet()
  parsed.replaceSync(css)
  const declarations = new Map()
  const fonts = []
  for (const rule of parsed.cssRules) {
    if (rule instanceof CSSFontFaceRule) {
      const family = rule.style.getPropertyValue('font-family')
      const src = resolveUrls(
        rule.style.getPropertyValue('src'),
        files,
        'font/',
      )
      if (
        !family ||
        !/^url\(/i.test(src) ||
        !/^url\("[^"]+"\)(?:\s+format\("[\w-]+"\))?$/i.test(src)
      ) {
        throw Error('Each font needs a family and a single bundled font URL.')
      }
      rule.style.setProperty('src', src)
      fonts.push(rule.cssText)
      continue
    }
    if (
      !(rule instanceof CSSStyleRule) ||
      rule.selectorText !== ':root' ||
      rule.cssRules.length
    ) {
      throw Error('Theme settings must be in a :root block.')
    }
    for (const key of rule.style) {
      const value = rule.style.getPropertyValue(key).trim()
      if (key === '--theme-base') {
        declarations.set(key, value)
        continue
      }
      if (!Object.hasOwn(properties, key))
        throw Error('Unknown theme setting: ' + key)
      const resolved = resolveUrls(value, files, 'image/')
      if (!CSS.supports(properties[key], resolved))
        throw Error('Invalid value for ' + key)
      declarations.set(key, resolved)
    }
  }
  const base = declarations.get('--theme-base')
  if (base !== 'light' && base !== 'dark')
    throw Error('Set --theme-base to light or dark.')
  declarations.delete('--theme-base')
  const name = file.name.replace(/\.(css|zip)$/i, '').trim()
  if (!name) throw Error('Give the theme file a name.')
  const overrides = Array.from(
    declarations,
    ([key, value]) => key + ': ' + value + ';',
  )
  const stylesheet = [...fonts, ':root { ' + overrides.join(' ') + ' }'].join(
    '\n',
  )
  if (stylesheet.length > maxBytes * 1.4)
    throw Error('Theme assets are too large.')
  return {
    id: 'custom:' + name.toLowerCase(),
    name,
    base,
    stylesheet,
    illustrated: declarations.has('--sidebar-art'),
  }
}
