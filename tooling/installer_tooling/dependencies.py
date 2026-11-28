"""Shared signed dependency contract and Qt IFW expression mapping.

Legacy strings mean a minimum version. Structured constraints reject unknown
keys so an older client cannot silently ignore a new compatibility condition.
"""
from .common import version


def bounds(value):
    if isinstance(value, str):
        version(value)
        return [('>=', value)]
    if not isinstance(value, dict):
        raise ValueError('Invalid dependency constraint')
    if set(value) == {'exact'}:
        version(value['exact'])
        return [('=', value['exact'])]
    if set(value) == {'minimum', 'maximum_exclusive'}:
        if version(value['minimum']) >= version(value['maximum_exclusive']):
            raise ValueError('Dependency range must be nonempty')
        return [('>=', value['minimum']), ('<', value['maximum_exclusive'])]
    raise ValueError('Dependency requires exact or minimum and maximum_exclusive')


def satisfies(actual, constraint):
    actual = version(actual)
    return all(actual == version(v) if op == '=' else
               actual >= version(v) if op == '>=' else actual < version(v)
               for op, v in bounds(constraint))


def qt_expressions(dependencies):
    # IFW 4.11 reselects installed dependencies when two predicates name the same
    # component. The native planner enforces the complete signed constraint;
    # this projection gives the worker ordering without unintended reinstalls.
    return [f'{name}->={bounds(constraint)[0][1]}'
            for name, constraint in dependencies.items()]
