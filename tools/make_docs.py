# Writes the how-to pages in docs/ from help/help.json (the same data the editor shows in Help > How To).
# Run it after changing help.json:  python tools/make_docs.py
import html, json, os, re

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DOCS = os.path.join(ROOT, 'docs')
SITE = 'https://github.com/bmgjet/Rust_Build/blob/main/'
NOTE = '<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->\n\n'

data = json.load(open(os.path.join(ROOT, 'help', 'help.json'), encoding='utf-8'))
sections = [(g['g'], s) for g in data['groups'] for s in g['s']]
page = {}   # topic id -> link
for _, s in sections:
    page.setdefault(s['id'], s['id'] + '.md')
    for g in (s.get('fl') or {}).get('groups', []):
        page.setdefault(g['id'], f"{s['id']}.md#{g['id']}")
    for f in s['f']:
        page.setdefault(f['id'], f"{s['id']}.md#{f['id']}")


def link(target):
    if target.startswith('#'):
        return page[target[1:]]   # a KeyError here is a dead link in help.json
    if target.startswith(SITE + 'docs/'):
        return target[len(SITE + 'docs/'):]
    if target.startswith(SITE):
        return '../' + target[len(SITE):]
    return target


def kbd(keys):
    return ' / '.join('<kbd>+</kbd>' if a == '+' else '+'.join(f'<kbd>{esc(k)}</kbd>' for k in a.split('+')) for a in keys.split(' / '))


def esc(s):
    s = html.escape(s, quote=False)
    return re.sub(r'([\\`*_\[\]|~#])', lambda m: f'&#{ord(m.group(1))};', s)


def inline(s):
    out = []
    for part in re.split(r'(\{\{k:.+?\}\}|\[lb\]|\[/?(?:b|i|code|url|indent|font_size)(?:=[^\]]*)?\])', s or ''):
        if part.startswith('{{k:') and part.endswith('}}'):
            out.append(kbd(part[4:-2]))
        elif part == '[lb]':
            out.append('&#91;')
        elif part.startswith('[url='):
            out.append(f'<a href="{html.escape(link(part[5:-1]))}">')
        elif part == '[/url]':
            out.append('</a>')
        elif re.fullmatch(r'\[/?(b|i|code)\]', part):
            out.append('<' + part[1:-1] + '>')
        elif re.fullmatch(r'\[/?(indent|font_size)(=.*)?\]', part):
            pass
        else:
            out.append(esc(part))
    return ''.join(out)


def body(s):
    """Text with headings, bullet lists and numbered lists."""
    out, last = [], ''
    for line in (s or '').split('\n'):
        plain = re.sub(r'^\[indent\]|\[/indent\]$', '', line).strip()
        h = re.fullmatch(r'\[b\]\[font_size=\d+\](.*)\[/font_size\]\[/b\]', plain)
        n = re.match(r'(\d+)\.\s+(.*)', plain)
        if h:
            kind, text = 'h', '#### ' + inline(h.group(1))
        elif plain.startswith('•'):
            kind, text = 'ul', '- ' + inline(plain[1:].strip())
        elif n:
            kind, text = 'ol', f'{n.group(1)}. ' + inline(n.group(2))
        else:
            kind, text = 'p', inline(plain)
        if text and out and not (kind == last and kind in ('ul', 'ol')):
            out.append('')
        if text:
            out.append(text)
            last = kind
    return '\n'.join(out) + '\n'


def picture(m):
    p = m['p']
    moving = os.path.join(DOCS, *p.split('/'))
    src = p if os.path.exists(moving) else '../help/' + p
    if not os.path.exists(os.path.join(DOCS, *src.split('/'))):
        raise SystemExit('missing picture: ' + p)
    cap = re.sub(r'<[^>]+>', '', inline(m.get('cap', '')))
    return f'<img src="{src}" alt="{cap.replace(chr(34), "&quot;")}">\n\n<sub>{inline(m.get("cap", ""))}</sub>\n'


def topic(f):
    out = [f'<a name="{f["id"]}"></a>\n\n## {inline(f["t"])}\n']
    where = ' ▸ '.join(f'<b>{esc(x)}</b>' for x in f.get('path', []))
    if f.get('keys'):
        where += (' &nbsp; ' if where else '') + kbd(f['keys'])
    if where:
        out.append(where + '\n')
    if f.get('what'):
        out.append(body(f['what']))
    if f.get('body'):
        out.append(body(f['body']))
    if f.get('steps'):
        out.append('\n'.join(f'{i}. {inline(s)}' for i, s in enumerate(f['steps'], 1)) + '\n')
    if f.get('ctl'):
        out.append('| Control | What it does |\n| --- | --- |\n' + '\n'.join('| ' + ' | '.join(inline(c).replace('\n', '<br>') for c in r) + ' |' for r in f['ctl']) + '\n')
    out += [f'> **Tip:** {inline(t)}\n' for t in f.get('tips', [])]
    out += [f'> **Note:** {inline(t)}\n' for t in f.get('warn', [])]
    if f.get('after'):
        out.append(body(f['after']))
    out += [picture(m) for m in f.get('media', [])]
    return '\n'.join(out)


def features(fl):
    out = [f'**{inline(fl["hero"])}**\n\n{inline(fl["sub"])}\n', '## What sets Rust Build apart\n',
           '\n'.join(f'- <a href="{page[a]}"><b>{inline(b)}</b></a>: {inline(c)}' for a, b, c in fl['hl']) + '\n']
    for g in fl['groups']:
        out.append(f'<a name="{g["id"]}"></a>\n\n## {inline(g["t"])}\n')
        out.append('\n'.join(f'- <a href="{page[a]}">{inline(b)}</a>: {inline(c)}' for a, b, c in g['items']) + '\n')
        if g.get('media'):
            out.append(picture(g['media']))
    return '\n'.join(out)


def write(name, text):
    with open(os.path.join(DOCS, name), 'w', encoding='utf-8', newline='\n') as f:
        f.write(NOTE + text.rstrip('\n') + '\n')


contents = ['# Rust Build how-to\n', 'The same pages are built into the editor: press <kbd>Shift</kbd>+<kbd>F1</kbd>, no internet needed.\n']
group = None
for i, (g, s) in enumerate(sections):
    if g != group:
        group = g
        contents.append(f'## {inline(g)}\n')
    if s['f']:
        contents.append(f'<details><summary><a href="{s["id"]}.md"><b>{inline(s["t"])}</b></a></summary>\n')
        contents.append('\n'.join(f'- [{inline(f.get("short") or f["t"])}]({page[f["id"]]})' for f in s['f']) + '\n\n</details>\n')
    else:
        contents.append(f'<a href="{s["id"]}.md"><b>{inline(s["t"])}</b></a>\n')
    nav = '[How-to contents](README.md)'
    if i:
        nav = f'← [{inline(sections[i - 1][1]["t"])}]({sections[i - 1][1]["id"]}.md) · ' + nav
    if i + 1 < len(sections):
        nav += f' · [{inline(sections[i + 1][1]["t"])}]({sections[i + 1][1]["id"]}.md) →'
    out = [nav + '\n', f'# {inline(s["t"])}\n']
    if s.get('intro'):
        out.append(body(s['intro']))
    if s.get('html'):
        out.append(body(s['html']))
    if s.get('fl'):
        out.append(features(s['fl']))
    if len(s['f']) > 1:
        out.append('\n'.join(f'- [{inline(f.get("short") or f["t"])}](#{f["id"]})' for f in s['f']) + '\n')
    out += [topic(f) for f in s['f']]
    out.append('---\n\n' + nav)
    write(s['id'] + '.md', '\n'.join(out))
write('README.md', '\n'.join(contents))
print(f'{len(sections)} pages, {len(page)} topics')
