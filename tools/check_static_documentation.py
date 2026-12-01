"""Audit and render installed guide/Python sites using a network-isolated browser."""
import argparse
from collections import Counter
from functools import lru_cache
from html.parser import HTMLParser
import json
import re
from pathlib import Path
import tempfile
from urllib.parse import unquote, urlsplit

if __package__:
    from .native_process import run_bounded
else:
    from native_process import run_bounded


class References(HTMLParser):
    def __init__(self):
        super().__init__()
        self.links = []

    def handle_starttag(self, tag, attributes):
        attributes = dict(attributes)
        if tag in ('script', 'img', 'iframe', 'source') and attributes.get('src'):
            self.links.append((True, attributes['src']))
        if tag in ('a', 'link') and attributes.get('href'):
            rel = attributes.get('rel', '').split()
            if tag == 'link' and any(value in rel for value in ('canonical', 'alternate')):
                return
            self.links.append((tag == 'link', attributes['href']))


def audit(root, kind):
    site = Path(root).resolve() / 'documentation' / kind
    resources, external = 0, Counter()
    pages = []

    @lru_cache(maxsize=16384)
    def exists(parent, relative):
        path = (parent / relative).resolve()
        return path.is_relative_to(site) and path.exists()

    for page in sorted(site.rglob('*.html')):
        if any(page.is_relative_to(site / runtime) for runtime in ('mathjax', 'mathjax-font')):
            continue
        parser = References()
        parser.feed(page.read_text(encoding='utf-8'))
        pages.append(str(page.relative_to(site)))
        for rendering, value in parser.links:
            location = urlsplit(value)
            if location.scheme or location.netloc:
                if rendering and location.scheme != 'data':
                    raise ValueError(f'External rendering resource in {page.name}: {value}')
                external[location.scheme] += 1
            elif location.path:
                if not exists(page.parent, unquote(location.path)):
                    raise ValueError(f'Missing or escaping local reference in {page}: {value}')
                resources += 1
    if not pages or 'index.html' not in pages or not (site / 'searchindex.js').is_file():
        raise ValueError('Documentation lacks pages, entry point or local search index')
    return {'kind': kind, 'pages': len(pages), 'local_references': resources,
            'external_links': dict(external)}


def render(browser, site, relative, work, name, *, equation=False, search=None):
    with tempfile.TemporaryDirectory(prefix='wpilib-static-doc-browser-') as profile:
        url = (site / relative).resolve().as_uri()
        if search:
            from urllib.parse import quote
            url += '?q=' + quote(search)
        result = run_bounded([browser, '--headless', '--no-sandbox', '--disable-gpu',
            '--disable-dev-shm-usage', '--disable-background-networking', '--no-first-run',
            '--no-default-browser-check', '--password-store=basic', '--use-mock-keychain',
            '--user-data-dir=' + profile, '--virtual-time-budget=15000', '--dump-dom', url], timeout=90)
    (work / (name + '.html')).write_text(result.stdout, encoding='utf-8')
    (work / (name + '.log')).write_text(result.stderr, encoding='utf-8')
    if result.returncode or '<html' not in result.stdout or '<body' not in result.stdout:
        raise ValueError('Documentation browser failed: ' + name)
    if equation and ('<mjx-container' not in result.stdout or '<mjx-merror' in result.stdout
                     or 'data-mjx-error' in result.stdout):
        raise ValueError('Offline equation rendering failed: ' + name)
    search_results = 0
    if search:
        results = re.search(r'<ul\b[^>]*class="search"[^>]*>(.*?)</ul>', result.stdout, re.S)
        search_results = len(re.findall(r'<li\b[^>]*>\s*<a\b[^>]*href=', results.group(1))) if results else 0
        if not search_results:
            raise ValueError('Offline documentation search produced no results: ' + name)
    return {'name': name, 'passed': True, 'math_containers': result.stdout.count('<mjx-container'),
            'search_results': search_results}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, required=True)
    parser.add_argument('--kind', choices=('guide', 'python'), required=True)
    parser.add_argument('--browser')
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--report', type=Path, required=True)
    args = parser.parse_args()
    args.work.mkdir(parents=True, exist_ok=False)
    result = audit(args.root, args.kind)
    result.update(status='passed', checks=[])
    if args.browser:
        site = args.root / 'documentation' / args.kind
        result['checks'].append(render(args.browser, site, 'index.html', args.work, 'index'))
        result['checks'].append(render(args.browser, site, 'search.html', args.work, 'search',
                                       search='joystick' if args.kind == 'guide' else 'DifferentialDrivePoseEstimator'))
        equations = ([p for p in site.rglob('*.html') if p.parent.name == 'wpimath.estimator'
                      and '<script>window.MathJax' in p.read_text(encoding='utf-8')] if args.kind == 'python' else
                     [site / 'docs/software/advanced-controls/introduction/introduction-to-pid.html'])
        if not equations:
            raise ValueError('Missing locked documentation equation examples')
        for i, page in enumerate(equations):
            result['checks'].append(render(args.browser, site, str(page.relative_to(site)), args.work,
                                          'equation-' + str(i), equation=True))
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(result, indent=2) + '\n', encoding='utf-8')
    print(json.dumps(result))


if __name__ == '__main__':
    main()
