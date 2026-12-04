"""Bounded literal metadata edits, verified by the publisher and owned by Qt undo."""
import json
import re
from .common import safe_path


def validate(values, prefix):
    if not isinstance(values, list) or len(values) > 8:
        raise ValueError('Invalid archive text replacements')
    seen = set()
    for value in values:
        if not isinstance(value, dict) or set(value) != {'path', 'search', 'replace'}:
            raise ValueError('Invalid archive text replacement')
        name = str(safe_path(value['path']))
        if not name.startswith(prefix + '/') or not re.fullmatch(r'[A-Za-z0-9._/-]+', name):
            raise ValueError('Replacement must name a literal file inside its archive prefix')
        for key in ('search', 'replace'):
            text = value[key]
            if (not isinstance(text, str) or not 0 < len(text) <= 256
                    or '@' in text or any(ord(c) < 32 or ord(c) > 126 for c in text)):
                raise ValueError('Replacement must be bounded literal ASCII without Qt variables')
        if name in seen:
            raise ValueError('Only one replacement is allowed per metadata file')
        seen.add(name)
    return values


def apply(root, values, prefix):
    for value in validate(values, prefix):
        path = root / value['path']
        if path.is_symlink() or not path.is_file() or not path.resolve().is_relative_to(root.resolve()):
            raise ValueError('Replacement requires a contained regular file')
        if path.stat().st_size > 1024 * 1024:
            raise ValueError('Replacement metadata exceeds its size limit')
        data = path.read_bytes()
        search = value['search'].encode('ascii')
        if data.count(search) != 1:
            raise ValueError('Archive replacement must match exactly once')
        path.write_bytes(data.replace(search, value['replace'].encode('ascii')))


def script(values, prefix):
    return ''.join('    component.addOperation("Replace", ' + ', '.join(json.dumps(text) for text in
        ('@TargetDir@/' + item['path'], item['search'], item['replace'], 'string')) + ');\n'
        for item in validate(values, prefix))
