"""Verify the whole repository, or a part of it: restore, check the formatting, build once, run the tests, on every system.

Unit and integration tests run in one process each. The UI tests run in a process per class, several at a time, because
Avalonia has one UI thread in a process. The classes are read from the built tests, never from a list kept by hand, and
every test found there must be in the results: a class that did not run fails the verification.
"""
import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from fnmatch import fnmatchcase
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import uuid
import xml.etree.ElementTree as ElementTree

ROOT = Path(__file__).resolve().parents[1]
PROJECTS = {'unit': 'Harness.Unit', 'integration': 'Harness.Integration', 'ui': 'Harness.Ui.Tests'}
TRX = '{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}'


def assembly(project, configuration):
    """The built test application; run with `dotnet`, so it needs no apphost that finds the runtime itself."""
    framework = ElementTree.parse(ROOT / 'Directory.Build.props').find('.//TargetFramework').text
    return ROOT / 'test' / project / 'bin' / configuration / framework / (project + '.dll')


def step(name, command):
    """Run one step with its output shown; True when it succeeded."""
    print('==', name, flush=True)
    start = time.monotonic()
    code = subprocess.run(command, cwd=ROOT).returncode
    print(f'== {name}: {"passed" if code == 0 else f"FAILED ({code})"} in {time.monotonic() - start:.0f} s', flush=True)
    return code == 0


def prepare(args):
    """Restore, formatting and build; True when all of them succeeded."""
    def binlog(name):
        return f'-bl:artifacts/{name}-{uuid.uuid4().hex}.binlog'

    if not args.no_restore and not step('restore', ['dotnet', 'restore', 'Harness.slnx', '--locked-mode', binlog('restore')]):
        return False
    good = True
    if not args.no_checks:
        good = step('tools', ['dotnet', 'tool', 'restore']) and step(
            'formatting', [sys.executable, str(ROOT / 'scripts/format_csharp.py'), '--check'])
    if args.no_build:
        return good
    build = ['dotnet', 'build', 'Harness.slnx', '--no-restore', '-c', args.configuration, binlog('build')]
    return step('build', build + (['-p:RunAnalyzers=false'] if args.no_checks else [])) and good


def tests_of(project, args):
    """How many test cases each method of the chosen classes has, by (class, method)."""
    listed = subprocess.run(
        ['dotnet', str(assembly(project, args.configuration)), '--list-tests', 'json'],
        cwd=ROOT, stdout=subprocess.PIPE, check=True,
    ).stdout.decode('utf-8-sig')
    names = Counter(
        (test['type']['namespace'] + '.' + test['type']['typeName'], test['type']['methodName'])
        for test in json.loads(listed)['tests']
    )
    chosen = args.filter_class
    return Counter({
        name: count for name, count in names.items()
        if not chosen or any(fnmatchcase(name[0], pattern) for pattern in chosen)
    })


def planned(tests, args):
    """The test processes as (name, project, options): the long-running ones first, UI classes by their number of tests."""
    runs = []
    for project, names in tests.items():
        classes = Counter()
        for (name, _), count in names.items():
            classes[name] += count
        if project == PROJECTS['ui']:
            runs += [(name, project, ['--filter-class', name]) for name, _ in classes.most_common()]
        else:
            filters = [option for name in classes for option in ('--filter-class', name)] if args.filter_class else []
            runs.append((project, project, ['--max-threads', str(args.threads), *filters]))
    return runs


class Runner:
    """Runs test processes and keeps what they wrote in one folder."""

    def __init__(self, args):
        self.args = args
        self.running = set()
        self.stopped = False

    def run(self, planned_run):
        name, project, options = planned_run
        if self.stopped:
            return name, None
        start = time.monotonic()
        log = self.args.results / (name + '.log')
        command = [
            'dotnet', str(assembly(project, self.args.configuration)), *options, '--progress', 'off',
            '--report-trx', '--report-trx-filename', name + '.trx', '--results-directory', str(self.args.results),
        ]
        with log.open('wb') as output:
            process = subprocess.Popen(command, cwd=ROOT, stdout=output, stderr=subprocess.STDOUT)
            self.running.add(process)
            try:
                code = process.wait()
            finally:
                self.running.discard(process)
        print(f'{"passed" if code == 0 else "FAILED"} {name} in {time.monotonic() - start:.0f} s', flush=True)
        if code:
            print(log.read_text('utf-8', 'replace'), flush=True)
        return name, code

    def run_all(self, runs):
        """The exit codes by name. UI classes share a few workers; the other projects run beside them."""
        ui = [run for run in runs if run[1] == PROJECTS['ui']]
        others = [run for run in runs if run[1] != PROJECTS['ui']]
        with ThreadPoolExecutor(self.args.ui_processes) as views, ThreadPoolExecutor(max(1, len(others))) as rest:
            started = [rest.submit(self.run, run) for run in others] + [views.submit(self.run, run) for run in ui]
            try:
                return dict(future.result() for future in started)
            except BaseException:
                self.stopped = True
                for process in list(self.running):
                    process.kill()
                raise


def results_of(folder):
    """Every result in the trx files, as (class, method, name, outcome, seconds)."""
    for path in sorted(folder.glob('*.trx')):
        tree = ElementTree.parse(path).getroot()
        methods = {test.get('id'): test.find(TRX + 'TestMethod') for test in tree.iter(TRX + 'UnitTest')}
        for result in tree.iter(TRX + 'UnitTestResult'):
            method = methods[result.get('testId')]
            hours, minutes, seconds = (result.get('duration') or '0:0:0').split(':')
            yield (method.get('className'), method.get('name'), result.get('testName'), result.get('outcome'),
                   int(hours) * 3600 + int(minutes) * 60 + float(seconds))


def report(tests, codes, args):
    """Print the slowest tests, what failed and what never ran; True when everything ran and passed."""
    results = list(results_of(args.results))
    outcomes = Counter(outcome for *_, outcome, _ in results)
    print(f'== slowest {args.slowest} tests (while others ran beside them)')
    for *_, name, _, seconds in sorted(results, key=lambda one: -one[4])[:args.slowest]:
        print(f'{seconds:7.1f} s  {name}')
    failed = [name for *_, name, outcome, _ in results if outcome not in ('Passed', 'NotExecuted')]
    for name in failed:
        print('FAILED', name)
    ran = Counter((name, method) for name, method, *_ in results)
    missing = sum(tests.values(), Counter()) - ran
    for (name, method), count in sorted(missing.items()):
        print(f'NOT RUN {name}.{method} ({count})')
    broken = [name for name, code in codes.items() if code]
    print(f'== {len(results)} tests: {outcomes["Passed"]} passed, {outcomes["NotExecuted"]} skipped, {len(failed)} failed, '
          f'{missing.total()} not run; {len(broken)} of {len(codes)} processes failed')
    return bool(results) and not failed and not missing and not broken


def test(args):
    args.results.mkdir(parents=True, exist_ok=True)
    for old in [*args.results.glob('*.trx'), *args.results.glob('*.log')]:
        old.unlink()
    chosen = args.project or list(PROJECTS)
    with ThreadPoolExecutor() as pool:
        listed = dict(zip(chosen, pool.map(lambda one: tests_of(PROJECTS[one], args), chosen)))
    tests = {PROJECTS[one]: names for one, names in listed.items() if names}
    print(f'== tests: up to {args.threads} threads and {args.ui_processes} UI processes', flush=True)
    start = time.monotonic()
    good = report(tests, Runner(args).run_all(planned(tests, args)), args)
    print(f'== tests: {"passed" if good else "FAILED"} in {time.monotonic() - start:.0f} s; results in {args.results}')
    return good


def options():
    cores = os.cpu_count() or 4
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--project', action='append', choices=list(PROJECTS), help='run only these tests (repeatable)')
    parser.add_argument('--filter-class', action='append', metavar='NAME',
                        help='run only these classes, with their namespace; * matches anything (repeatable)')
    parser.add_argument('--no-restore', action='store_true', help='the packages are restored')
    parser.add_argument('--no-checks', action='store_true', help='leave out the formatting and the analyzers')
    parser.add_argument('--no-build', action='store_true', help='test what is built')
    parser.add_argument('--no-tests', action='store_true', help='stop after the build')
    parser.add_argument('-c', '--configuration', default='Debug')
    parser.add_argument('--threads', type=int, default=cores, help='test threads of a project (default: the cores)')
    parser.add_argument('--ui-processes', type=int, default=max(3, cores // 4), help='UI test classes at a time')
    parser.add_argument('--slowest', type=int, default=15, help='how many of the slowest tests to print')
    parser.add_argument('--results', type=Path, default=ROOT / 'artifacts/tests', help='where the logs and trx files go; older ones there are removed')
    args = parser.parse_args()
    args.results = args.results.resolve()
    return args


def main():
    # names of tests may have characters that a redirected Windows console cannot show
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    args = options()
    start = time.monotonic()
    good = prepare(args)
    # a formatting difference or a violation stops here: the tests would have to run again after the fix
    if good and not args.no_tests:
        good = test(args)
    print(f'== {"passed" if good else "FAILED"} in {time.monotonic() - start:.0f} s')
    return 0 if good else 1


if __name__ == '__main__':
    raise SystemExit(main())
