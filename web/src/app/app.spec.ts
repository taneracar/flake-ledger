import { HttpErrorResponse, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { App, problemMessage } from './app';
import type { QuarantineView, TestDetail, TestSummary } from './api';

function summary(name: string, verdict: TestSummary['verdict'], extra: Partial<TestSummary> = {}): TestSummary {
  return {
    testId: `web.Cart::${name}`, suite: 'web.Cart', name, verdict, reason: `${verdict} because`, runs: 10,
    failures: 2, flipRate: 0.25, sameCommitFlips: verdict === 'flaky' ? 1 : 0, trailingFailures: 0,
    lastOutcome: 'passed', avgDurationSec: 0.4, topFingerprint: null, quarantined: false, ...extra,
  };
}

const TESTS = [
  summary('coupon', 'flaky', { topFingerprint: 'timeout after <n>ms' }),
  summary('totals', 'stable', { failures: 0, flipRate: 0 }),
];

const DETAIL: TestDetail = {
  summary: TESTS[0],
  history: [
    { runSeq: 2, runId: 'r1', attempt: 2, commit: 'aaaaaaa1', outcome: 'passed', flakyInRun: false, durationSec: 0.1, message: null, fingerprint: null },
    { runSeq: 1, runId: 'r1', attempt: 1, commit: 'aaaaaaa1', outcome: 'failed', flakyInRun: false, durationSec: 0.1, message: 'Timeout after 5000ms', fingerprint: 'timeout after <n>ms' },
  ],
  fingerprints: [{ fingerprint: 'timeout after <n>ms', count: 1 }],
  quarantine: null,
};

describe('App', () => {
  let fixture: ComponentFixture<App>;
  let http: HttpTestingController;
  let el: HTMLElement;

  async function boot(tests: TestSummary[] = TESTS, quarantines: QuarantineView[] = []) {
    fixture = TestBed.createComponent(App);
    el = fixture.nativeElement;
    fixture.detectChanges();
    http.expectOne('/api/branches').flush(['feat/x', 'main']);
    http.expectOne((r) => r.url === '/api/tests' && r.params.get('branch') === 'main').flush(tests);
    http.expectOne('/api/quarantine').flush(quarantines);
    await fixture.whenStable();
    fixture.detectChanges();
  }

  const rows = () => [...el.querySelectorAll('tbody tr')].map((r) => r.querySelector('.name')!.textContent!.trim());
  const click = async (target: Element | null) => {
    (target as HTMLElement).click();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  const chip = (label: string) => [...el.querySelectorAll<HTMLButtonElement>('.chip')].find((b) => b.textContent!.includes(label))!;

  beforeEach(() => {
    TestBed.configureTestingModule({ imports: [App], providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('lists tests with verdict counts and fingerprints', async () => {
    await boot();
    expect(rows()).toEqual(['coupon', 'totals']);
    expect(chip('Flaky').textContent).toContain('1');
    expect(chip('Stable').textContent).toContain('1');
    expect(el.querySelector('.fp')!.textContent).toBe('timeout after <n>ms');
  });

  it('filters by verdict chip and toggles back', async () => {
    await boot();
    await click(chip('Stable'));
    expect(rows()).toEqual(['totals']);
    expect(chip('Stable').getAttribute('aria-pressed')).toBe('true');
    await click(chip('Stable'));
    expect(rows()).toEqual(['coupon', 'totals']);
  });

  it('filters by search text', async () => {
    await boot();
    const input = el.querySelector<HTMLInputElement>('input[type=search]')!;
    input.value = 'COUP';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(rows()).toEqual(['coupon']);
  });

  it('shows the upload hint when a branch has no results', async () => {
    await boot([]);
    expect(el.querySelector('.empty')!.textContent).toContain('No results on main yet');
  });

  it('shows an error with retry when the API is down', async () => {
    fixture = TestBed.createComponent(App);
    el = fixture.nativeElement;
    fixture.detectChanges();
    http.expectOne('/api/branches').flush(null, { status: 0, statusText: 'Unknown Error' });
    http.expectOne((r) => r.url === '/api/tests').error(new ProgressEvent('error'), { status: 0 });
    http.expectOne('/api/quarantine').flush([]);
    fixture.detectChanges();
    expect(el.querySelector('[role=alert]')!.textContent).toContain('Cannot reach the API');
    await click(el.querySelector('[role=alert] button'));
    http.expectOne((r) => r.url === '/api/tests').flush(TESTS);
    fixture.detectChanges();
    expect(rows()).toEqual(['coupon', 'totals']);
  });

  it('opens a test, groups history by commit and marks the mixed commit', async () => {
    await boot();
    await click(el.querySelector('tbody .row-link'));
    http.expectOne((r) => r.url === '/api/test' && r.params.get('id') === 'web.Cart::coupon').flush(DETAIL);
    fixture.detectChanges();
    expect(el.querySelector('#detail-title')!.textContent).toBe('coupon');
    const commits = el.querySelectorAll('.strip .commit');
    expect(commits.length).toBe(1);
    expect(commits[0].classList).toContain('mixed');
    const cells = [...commits[0].querySelectorAll('.cell')].map((c) => c.getAttribute('data-outcome'));
    expect(cells).toEqual(['failed', 'passed']);
  });

  it('validates the quarantine form before calling the API', async () => {
    await boot();
    await click(el.querySelector('tbody .row-link'));
    http.expectOne((r) => r.url === '/api/test').flush(DETAIL);
    fixture.detectChanges();

    await click(el.querySelector('form button[type=submit]'));
    expect(el.querySelectorAll('.field-error').length).toBe(2);
    expect(el.querySelector('#q-reason')!.getAttribute('aria-invalid')).toBe('true');
    http.expectNone('/api/quarantine');
  });

  it('quarantines a flaky test and refreshes list, quarantine and detail', async () => {
    await boot();
    await click(el.querySelector('tbody .row-link'));
    http.expectOne((r) => r.url === '/api/test').flush(DETAIL);
    fixture.detectChanges();

    for (const [id, value] of [['#q-reason', 'Times out on slow runners'], ['#q-owner', 'web team']]) {
      const input = el.querySelector<HTMLInputElement>(id)!;
      input.value = value;
      input.dispatchEvent(new Event('input'));
    }
    await click(el.querySelector('form button[type=submit]'));

    const post = http.expectOne((r) => r.method === 'POST' && r.url === '/api/quarantine');
    expect(post.request.body).toEqual({ testId: 'web.Cart::coupon', reason: 'Times out on slow runners', owner: 'web team' });
    const q: QuarantineView = {
      testId: 'web.Cart::coupon', reason: 'Times out on slow runners', owner: 'web team', createdAt: '2026-12-04T00:00:00Z',
      consecutivePasses: 0, releaseAfter: 10, readyToRelease: false,
    };
    post.flush(q);

    http.expectOne((r) => r.url === '/api/tests').flush([{ ...TESTS[0], quarantined: true }, TESTS[1]]);
    http.expectOne((r) => r.method === 'GET' && r.url === '/api/quarantine').flush([q]);
    http.expectOne((r) => r.url === '/api/test').flush({ ...DETAIL, summary: { ...DETAIL.summary, quarantined: true }, quarantine: q });
    fixture.detectChanges();

    expect(el.querySelector('.tabs .badge')!.textContent).toBe('1');
    expect(el.querySelector('.detail')!.textContent).toContain('0 / 10 clean passes');
    expect(el.querySelector('form')).toBeNull();
  });

  it('shows the API error when quarantining fails', async () => {
    await boot();
    await click(el.querySelector('tbody .row-link'));
    http.expectOne((r) => r.url === '/api/test').flush(DETAIL);
    fixture.detectChanges();
    for (const id of ['#q-reason', '#q-owner']) {
      const input = el.querySelector<HTMLInputElement>(id)!;
      input.value = 'x';
      input.dispatchEvent(new Event('input'));
    }
    await click(el.querySelector('form button[type=submit]'));
    http.expectOne((r) => r.method === 'POST').flush({ detail: 'Test is already quarantined.' }, { status: 409, statusText: 'Conflict' });
    fixture.detectChanges();
    expect(el.querySelector('.detail [role=alert]')!.textContent).toContain('already quarantined');
  });

  it('ignores a late detail response for a test that is no longer selected', async () => {
    await boot();
    const links = el.querySelectorAll('tbody .row-link');
    await click(links[0]);
    const first = http.expectOne((r) => r.params.get('id') === 'web.Cart::coupon');
    await click(links[1]);
    const second = http.expectOne((r) => r.params.get('id') === 'web.Cart::totals');
    second.flush({ ...DETAIL, summary: TESTS[1] });
    first.flush(DETAIL);
    fixture.detectChanges();
    expect(el.querySelector('#detail-title')!.textContent).toBe('totals');
  });

  it('switching branch reloads tests for that branch and closes the detail', async () => {
    await boot();
    await click(el.querySelector('tbody .row-link'));
    http.expectOne((r) => r.url === '/api/test').flush(DETAIL);
    const select = el.querySelector<HTMLSelectElement>('.branch select')!;
    select.value = 'feat/x';
    select.dispatchEvent(new Event('change'));
    http.expectOne((r) => r.url === '/api/tests' && r.params.get('branch') === 'feat/x').flush([TESTS[1]]);
    fixture.detectChanges();
    expect(rows()).toEqual(['totals']);
    expect(el.querySelector('.detail')).toBeNull();
  });

  it('lists quarantines with progress and releases one', async () => {
    const q: QuarantineView = {
      testId: 'web.Cart::coupon', reason: 'slow runner', owner: 'web', createdAt: '2026-12-04T00:00:00Z',
      consecutivePasses: 10, releaseAfter: 10, readyToRelease: true,
    };
    await boot(TESTS, [q]);
    await click(el.querySelectorAll('.tabs button')[1]);
    expect(el.querySelector('.q-list')!.textContent).toContain('Ready to release');
    await click(el.querySelector('.q-list .secondary'));
    const del = http.expectOne((r) => r.method === 'DELETE');
    expect(del.request.params.get('id')).toBe('web.Cart::coupon');
    del.flush(null, { status: 204, statusText: 'No Content' });
    http.expectOne((r) => r.url === '/api/tests').flush(TESTS);
    http.expectOne((r) => r.url === '/api/quarantine').flush([]);
    fixture.detectChanges();
    expect(el.querySelector('.quarantine')!.textContent).toContain('Nothing is quarantined');
  });
});

describe('problemMessage', () => {
  it('prefers the ProblemDetails detail, then title, then status', () => {
    expect(problemMessage(new HttpErrorResponse({ status: 409, error: { detail: 'd', title: 't' } }))).toBe('d');
    expect(problemMessage(new HttpErrorResponse({ status: 400, error: { title: 't' } }))).toBe('t');
    expect(problemMessage(new HttpErrorResponse({ status: 500, error: null }))).toBe('Request failed (500).');
    expect(problemMessage(new HttpErrorResponse({ status: 0 }))).toContain('Cannot reach');
    expect(problemMessage(new Error('x'))).toBe('Something went wrong.');
  });
});
