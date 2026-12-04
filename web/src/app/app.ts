import { HttpErrorResponse } from '@angular/common/http';
import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { LedgerApi, type QuarantineView, type TestDetail, type TestSummary, type Verdict } from './api';
import { VERDICTS, VERDICT_LABEL, counts, filterTests, percent } from './format';
import { TestDetailPanel } from './test-detail';

type Tab = 'tests' | 'quarantine';

export function problemMessage(err: unknown): string {
  if (err instanceof HttpErrorResponse) {
    if (err.status === 0) return 'Cannot reach the API. Is it running?';
    const body = err.error as { detail?: string; title?: string } | null;
    return body?.detail ?? body?.title ?? `Request failed (${err.status}).`;
  }
  return 'Something went wrong.';
}

@Component({
  selector: 'app-root',
  imports: [TestDetailPanel],
  templateUrl: './app.html',
})
export class App implements OnInit {
  private readonly api = inject(LedgerApi);

  protected readonly tab = signal<Tab>('tests');
  protected readonly branches = signal<string[]>([]);
  protected readonly branch = signal('main');
  protected readonly tests = signal<TestSummary[]>([]);
  protected readonly loading = signal(true);
  protected readonly loadError = signal<string | null>(null);
  protected readonly verdict = signal<Verdict | 'all'>('all');
  protected readonly query = signal('');

  protected readonly selectedId = signal<string | null>(null);
  protected readonly detail = signal<TestDetail | null>(null);
  protected readonly busy = signal(false);
  protected readonly actionError = signal<string | null>(null);

  protected readonly quarantines = signal<QuarantineView[]>([]);

  protected readonly counts = computed(() => counts(this.tests()));
  protected readonly visible = computed(() => filterTests(this.tests(), this.verdict(), this.query()));

  protected readonly verdicts = VERDICTS;
  protected readonly label = VERDICT_LABEL;
  protected readonly percent = percent;

  ngOnInit(): void {
    this.api.branches().subscribe({
      next: (b) => this.branches.set(b.length ? b : ['main']),
      error: () => this.branches.set(['main']),
    });
    this.loadTests();
    this.loadQuarantines();
  }

  protected loadTests(): void {
    this.loading.set(true);
    this.loadError.set(null);
    this.api.tests(this.branch()).subscribe({
      next: (t) => {
        this.tests.set(t);
        this.loading.set(false);
      },
      error: (e) => {
        this.loadError.set(problemMessage(e));
        this.loading.set(false);
      },
    });
  }

  protected loadQuarantines(): void {
    this.api.quarantines().subscribe({ next: (q) => this.quarantines.set(q), error: () => {} });
  }

  protected setBranch(event: Event): void {
    this.branch.set((event.target as HTMLSelectElement).value);
    this.closeDetail();
    this.loadTests();
  }

  protected setVerdict(v: Verdict | 'all'): void {
    this.verdict.set(this.verdict() === v ? 'all' : v);
  }

  protected setQuery(event: Event): void {
    this.query.set((event.target as HTMLInputElement).value);
  }

  protected select(id: string): void {
    this.selectedId.set(id);
    this.actionError.set(null);
    this.api.detail(id, this.branch()).subscribe({
      next: (d) => {
        // Ignore a late response for a test the user has already moved away from.
        if (this.selectedId() === id) this.detail.set(d);
      },
      error: (e) => this.actionError.set(problemMessage(e)),
    });
  }

  protected closeDetail(): void {
    this.selectedId.set(null);
    this.detail.set(null);
  }

  protected onQuarantine(testId: string, req: { reason: string; owner: string }): void {
    this.busy.set(true);
    this.actionError.set(null);
    this.api.quarantine(testId, req.reason, req.owner).subscribe({
      next: () => this.afterChange(testId),
      error: (e) => {
        this.actionError.set(problemMessage(e));
        this.busy.set(false);
      },
    });
  }

  protected onRelease(testId: string): void {
    this.busy.set(true);
    this.actionError.set(null);
    this.api.release(testId).subscribe({
      next: () => this.afterChange(testId),
      error: (e) => {
        this.actionError.set(problemMessage(e));
        this.busy.set(false);
      },
    });
  }

  private afterChange(testId: string): void {
    this.busy.set(false);
    this.loadTests();
    this.loadQuarantines();
    if (this.selectedId() === testId) this.select(testId);
  }

  protected openFromQuarantine(testId: string): void {
    this.tab.set('tests');
    this.select(testId);
  }
}
