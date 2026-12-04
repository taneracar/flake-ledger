import type { HistoryEntry, TestSummary } from './api';
import { counts, filterTests, groupByCommit, outcomeLabel, percent, shortSha, validateQuarantine } from './format';

function h(runSeq: number, commit: string, outcome: HistoryEntry['outcome'], flakyInRun = false): HistoryEntry {
  return { runSeq, runId: `r${runSeq}`, attempt: 1, commit, outcome, flakyInRun, durationSec: 0.1, message: null, fingerprint: null };
}

function t(testId: string, verdict: TestSummary['verdict']): TestSummary {
  const [suite, name] = testId.split('::');
  return {
    testId, suite, name, verdict, reason: '', runs: 5, failures: 0, flipRate: 0, sameCommitFlips: 0,
    trailingFailures: 0, lastOutcome: 'passed', avgDurationSec: 0, topFingerprint: null, quarantined: false,
  };
}

describe('percent', () => {
  it('rounds and handles edges', () => {
    expect(percent(0)).toBe('0%');
    expect(percent(-1)).toBe('0%');
    expect(percent(Number.NaN)).toBe('0%');
    expect(percent(0.004)).toBe('<1%');
    expect(percent(0.2)).toBe('20%');
    expect(percent(0.666)).toBe('67%');
    expect(percent(1)).toBe('100%');
  });
});

describe('shortSha', () => {
  it('keeps seven characters', () => expect(shortSha('abcdef0123456789')).toBe('abcdef0'));
});

describe('counts and filterTests', () => {
  const tests = [t('web.Cart::coupon', 'flaky'), t('api.Tax::ca', 'stable'), t('api.Tax::ny', 'stable')];

  it('counts every verdict, including zeros', () => {
    expect(counts(tests)).toEqual({ broken: 0, flaky: 1, suspect: 0, insufficient: 0, stable: 2 });
  });

  it('filters by verdict and case-insensitive query on the full id', () => {
    expect(filterTests(tests, 'all', '').length).toBe(3);
    expect(filterTests(tests, 'stable', '').map((x) => x.name)).toEqual(['ca', 'ny']);
    expect(filterTests(tests, 'all', '  API.tax ').length).toBe(2);
    expect(filterTests(tests, 'flaky', 'tax')).toEqual([]);
  });
});

describe('groupByCommit', () => {
  it('orders commits oldest first and keeps attempts together', () => {
    const groups = groupByCommit([h(4, 'bbb', 'passed'), h(1, 'aaa', 'failed'), h(3, 'bbb', 'failed'), h(2, 'aaa', 'failed')]);
    expect(groups.map((g) => g.commit)).toEqual(['aaa', 'bbb']);
    expect(groups[1].entries.map((e) => e.runSeq)).toEqual([3, 4]);
  });

  it('marks same-commit pass and fail as mixed, but not consistent failure', () => {
    const groups = groupByCommit([h(1, 'aaa', 'failed'), h(2, 'aaa', 'failed'), h(3, 'bbb', 'failed'), h(4, 'BBB', 'passed')]);
    expect(groups.map((g) => g.mixed)).toEqual([false, true]);
    expect(groups.length).toBe(2);
  });

  it('marks a pass-after-retry as mixed', () => {
    expect(groupByCommit([h(1, 'a', 'passed', true)])[0].mixed).toBe(true);
  });

  it('does not mutate its input', () => {
    const input = [h(2, 'b', 'passed'), h(1, 'a', 'passed')];
    groupByCommit(input);
    expect(input.map((x) => x.runSeq)).toEqual([2, 1]);
  });
});

describe('outcomeLabel', () => {
  it('names the commit, run and outcome', () => {
    expect(outcomeLabel(h(1, 'abcdef0123', 'failed'))).toBe('abcdef0 · run r1 attempt 1: failed');
    expect(outcomeLabel(h(1, 'abcdef0123', 'passed', true))).toContain('passed after retry');
  });
});

describe('validateQuarantine', () => {
  it('requires both fields', () => {
    expect(validateQuarantine(' ', '')).toEqual({ reason: expect.any(String), owner: expect.any(String) });
    expect(validateQuarantine('slow runner', 'web team')).toEqual({});
  });

  it('caps lengths like the API does', () => {
    expect(validateQuarantine('x'.repeat(501), 'o').reason).toBeDefined();
    expect(validateQuarantine('r', 'o'.repeat(101)).owner).toBeDefined();
    expect(validateQuarantine('x'.repeat(500), 'o'.repeat(100))).toEqual({});
  });
});
