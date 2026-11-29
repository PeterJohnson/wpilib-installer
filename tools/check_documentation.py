"""Check installed API pages and render C++ equations with no network access.

Run inside a network-disabled browser container for offline acceptance. This is
not an audit of every upstream prose assertion or every browser interaction.
"""
import argparse
from collections import Counter
from html.parser import HTMLParser
from functools import lru_cache
import json
import os
import sys
from pathlib import Path
import re
import tempfile
from urllib.parse import unquote, urlsplit

if __package__:
    from .native_process import run_bounded
else:
    from native_process import run_bounded


class References(HTMLParser):
    def __init__(self):
        super().__init__(); self.links = []

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag in ('script', 'img', 'iframe', 'source') and attrs.get('src'):
            self.links.append((tag, attrs['src']))
        if tag in ('link', 'a') and attrs.get('href'):
            self.links.append((tag, attrs['href']))


def audit(root):
    root = Path(root).resolve()
    results = []
    for kind in ('cpp', 'java'):
        directory = root / 'documentation' / kind
        count, local, external = 0, 0, Counter()

        @lru_cache(maxsize=16384)
        def available(parent, path):
            # Generated API pages repeat the same navigation and stylesheet
            # paths. Resolve each unique reference once per audit, including
            # symlinks, without retaining results across installation changes.
            target = (parent / path).resolve()
            return target.is_relative_to(directory) and target.exists()

        for page in sorted(directory.rglob('*.html')):
            if page.is_relative_to(directory / 'mathjax'): continue
            count += 1
            parser = References(); parser.feed(page.read_text(encoding='utf-8'))
            for tag, value in parser.links:
                url = urlsplit(value)
                if url.scheme or url.netloc:
                    # References to external sites remain ordinary optional links;
                    # page rendering itself must not depend on remote resources.
                    if tag != 'a' and url.scheme != 'data':
                        raise ValueError(f'External rendering resource in {page.name}: {value}')
                    external[url.scheme] += 1
                    continue
                if not url.path: continue
                if not available(page.parent, unquote(url.path)):
                    raise ValueError(f'Unavailable local reference in {page.name}: {value}')
                local += 1
        if not count or not (directory / 'index.html').is_file():
            raise ValueError('Missing documentation pages or entry point')
        results.append({'kind': kind, 'pages': count, 'local_references': local,
                        'external_links': dict(external)})
    return results



def native_browser():
    """Use an explicit CI browser when configured, otherwise a desktop browser."""
    configured = os.environ.get('WPILIB_DOCUMENTATION_BROWSER')
    if configured:
        browser = Path(configured)
        if not browser.is_file():
            raise ValueError('Configured documentation browser is missing')
        return str(browser.resolve())
    candidates = ([Path('/Applications/Google Chrome.app/Contents/MacOS/Google Chrome')] if sys.platform == 'darwin' else
                  [Path(os.environ.get(base, '')) / suffix for base in ('ProgramFiles', 'ProgramFiles(x86)')
                   for suffix in ('Google/Chrome/Application/chrome.exe', 'Microsoft/Edge/Application/msedge.exe')])
    browser = next((str(path) for path in candidates if path.is_file()), None)
    if browser is None:
        raise ValueError('Native documentation acceptance requires a configured browser, Chrome or Edge')
    return browser


def render(browser, page, output, *, math=False):
    # Disposable test profiles must not prompt for a desktop keychain or defaults.
    with tempfile.TemporaryDirectory(prefix='wpilib-doc-browser-') as profile:
        result = run_bounded([browser, '--headless', '--no-sandbox', '--disable-gpu',
            '--disable-dev-shm-usage', '--disable-background-networking', '--no-first-run',
            '--no-default-browser-check', '--password-store=basic', '--use-mock-keychain',
            '--user-data-dir=' + profile, '--virtual-time-budget=15000', '--dump-dom',
            page.resolve().as_uri()], timeout=90)
        output.mkdir(parents=True, exist_ok=True)
        (output / 'browser.log').write_text(result.stderr, encoding='utf-8')
        (output / 'page.html').write_text(result.stdout, encoding='utf-8')
    if result.returncode or '<title>' not in result.stdout or 'ERR_FILE_NOT_FOUND' in result.stdout:
        raise ValueError(f'Browser could not display the installed documentation (exit {result.returncode}): {result.stderr[-2000:]}')
    if math and not re.search(r'class="MathJax"[^>]*id="MathJax-Element-\d+-Frame"', result.stdout):
        raise ValueError('C++ equations were not typeset using the local MathJax runtime')
    return {'page': page.name, 'browser': str(browser), 'rendered': True, 'math_typeset': math}


def check(a):
    root = a.root.resolve()
    result = {'links': audit(root), 'browser': []}
    if a.browser:
        for kind in ('cpp', 'java'):
            result['browser'].append(render(a.browser, root / 'documentation' / kind / 'index.html', a.output / kind))
        # This upstream page contains real displayed equations, rather than a
        # synthetic HTML page that would test only the runtime in isolation.
        equation = root / 'documentation/cpp/namespacegcem.html'
        if 'formulaDsp' not in equation.read_text(encoding='utf-8'):
            raise ValueError('Reviewed equation page is absent or changed')
        result['browser'].append(render(a.browser, equation, a.output / 'equations', math=True))
    a.output.mkdir(parents=True, exist_ok=True)
    (a.output / 'documentation-report.json').write_text(json.dumps(result, indent=2) + '\n')
    print(json.dumps(result), flush=True)


if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--root', type=Path, required=True)
    p.add_argument('--output', type=Path, required=True)
    p.add_argument('--browser')
    check(p.parse_args())
