"""Maintain the embedded English UI catalog from readable T/F source messages."""
import argparse
import json
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[1]
# UI call sites use ordinary C# string literals, whose escaping here is also JSON.
MESSAGE = re.compile(r'\b(?:T|F)\s*\(\s*("(?:\\.|[^"\\])*")')
LITERAL = re.compile(r'"(?:\\.|[^"\\])*"')


def catalog():
    messages = {json.loads(match.group(1)) for path in (ROOT / 'client/app').glob('*.cs')
                for match in MESSAGE.finditer(path.read_text(encoding="utf-8"))}
    # User-facing exception summaries live in the core so GUI and CLI share their
    # classification. Only the GUI translates their text; protocol keys stay fixed.
    messages.update(json.loads(match.group()) for match in LITERAL.finditer(
        (ROOT / 'client/core/OperationFailure.cs').read_text(encoding="utf-8")))
    for name in ('NetworkOptions', 'NetworkTransport'):
        for match in LITERAL.finditer((ROOT / f'client/core/{name}.cs').read_text(encoding="utf-8")):
            text = json.loads(match.group())
            if text and text[0].isupper() and text != text.upper() and ' ' in text:
                messages.add(text)
    consequence = re.search(r'public const string Consequence\s*=\s*("(?:\\.|[^"\\])*")',
                            (ROOT / 'client/core/CacheCleanup.cs').read_text(encoding="utf-8"))
    messages.add(json.loads(consequence.group(1)))
    return {'schema': 1, 'language': 'en', 'messages': {text: text for text in sorted(messages)}}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true')
    args = parser.parse_args()
    path = ROOT / 'client/app/translations/en.json'
    expected = catalog()
    if args.check:
        if json.loads(path.read_text(encoding="utf-8")) != expected:
            raise SystemExit('UI catalog is stale. Run python tools/ui_catalog.py')
    else:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(expected, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(f"Checked {len(expected['messages'])} source UI messages")


if __name__ == '__main__':
    main()
