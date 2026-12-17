import { Component, OnInit, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { AuthService } from '../../core/services/auth.service';
import { ThemeService } from '../../core/services/theme.service';

@Component({
  selector: 'app-landing',
  standalone: true,
  imports: [RouterLink],
  template: `
    <div class="landing-root">
      <header class="landing-nav">
        <div class="landing-inner landing-nav-row">
          <a class="brand-lockup" routerLink="/" style="padding: 0;">
            <div class="brand-left">
              <div class="brand-glyph" aria-hidden="true">
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round">
                  <path d="M21 12a9 9 0 0 0-9-9 9.75 9.75 0 0 0-6.74 2.74L3 8" />
                  <path d="M3 3v5h5" />
                  <path d="M3 12a9 9 0 0 0 9 9 9.75 9.75 0 0 0 6.74-2.74L21 16" />
                  <path d="M16 16h5v5" />
                </svg>
              </div>
              <div>
                <span class="brand-name">eBay Manager</span>
                <span class="brand-sub">Used Auto Parts Console</span>
              </div>
            </div>
          </a>

          <div class="landing-nav-actions">
            <button type="button" class="theme-toggle" (click)="theme.toggle()" title="Switch Light / Dark theme">
              {{ theme.theme() === 'light' ? 'Dark' : 'Light' }}
            </button>
            <a class="btn" routerLink="/login">Sign in</a>
            @if (registrationEnabled()) {
              <a class="btn accent" routerLink="/signup">Start Free Workspace</a>
            }
          </div>
        </div>
      </header>

      <main class="landing-inner">
        <section class="landing-hero">
          <div class="pill info" style="margin-bottom: 14px; font-weight: 600;">
            Built for Used OEM Auto Parts &amp; Dismantlers
          </div>
          <h1 class="landing-title">
            List, Sync &amp; Protect 100k+ Auto Parts on eBay Motors
          </h1>
          <p class="landing-subtitle">
            Upload Excel or CSV catalogs up to 100,000 parts, decode VIN fitment automatically,
            prevent overselling with background sold-order sync, and manage your entire eBay store from one fast browser workspace — zero software to install.
          </p>

          <div class="landing-cta-row">
            @if (registrationEnabled()) {
              <a class="btn accent landing-cta-lg" routerLink="/signup">Start Free Workspace →</a>
            }
            <a class="btn landing-cta-lg" routerLink="/login">Sign In to Workspace</a>
          </div>

          <div class="landing-trust muted">
            <span>Zero installation (100% web)</span>
            <span>·</span>
            <span>Official 1-click eBay OAuth</span>
            <span>·</span>
            <span>Isolated per-yard SQL workspace</span>
          </div>
        </section>

        <section class="polaris-card polaris-card-pad" style="margin-bottom: 24px;">
          <div style="display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 8px; margin-bottom: 14px;">
            <div>
              <h2 style="margin: 0; font-size: 16px;">Live in 60 seconds — 3 simple steps</h2>
              <div class="muted" style="font-size: 12.5px;">No developer keys or desktop setup needed. Just sign in and connect your eBay store.</div>
            </div>
            <span class="pill ok">Self-Serve Onboarding</span>
          </div>

          <div class="landing-steps">
            <div class="setup-step" style="align-items: flex-start;">
              <div class="setup-step-left" style="align-items: flex-start;">
                <div class="step-circle">1</div>
                <div>
                  <div style="font-weight: 650; font-size: 13.5px;">Create your workspace</div>
                  <div class="muted" style="font-size: 12.5px; margin-top: 2px;">
                    Enter your yard/store name, work email, and password. Your isolated database tenant is provisioned instantly.
                  </div>
                </div>
              </div>
            </div>

            <div class="setup-step" style="align-items: flex-start;">
              <div class="setup-step-left" style="align-items: flex-start;">
                <div class="step-circle">2</div>
                <div>
                  <div style="font-weight: 650; font-size: 13.5px;">Connect eBay in 1 click</div>
                  <div class="muted" style="font-size: 12.5px; margin-top: 2px;">
                    Click Connect eBay, approve with your normal eBay Seller login, and we auto-sync your active &amp; ended listings.
                  </div>
                </div>
              </div>
            </div>

            <div class="setup-step" style="align-items: flex-start;">
              <div class="setup-step-left" style="align-items: flex-start;">
                <div class="step-circle">3</div>
                <div>
                  <div style="font-weight: 650; font-size: 13.5px;">Bulk list, delist, or relist</div>
                  <div class="muted" style="font-size: 12.5px; margin-top: 2px;">
                    Drop in an Excel (.xlsx) or CSV sheet up to 100k rows with live validation, Pause/Resume, and full audit history.
                  </div>
                </div>
              </div>
            </div>
          </div>
        </section>

        <section class="landing-features">
          <div class="polaris-card polaris-card-pad">
            <h3 class="feat-title">100k Streaming Bulk Studio</h3>
            <p class="muted feat-desc">
              Upload Excel or CSV files to bulk Add, Delist, or Relist. Uses 25-item Bulk Sell Inventory API and auto-chunks Production eBay Sell Feed FX_LISTING up to 150k lines.
            </p>
          </div>
          <div class="polaris-card polaris-card-pad">
            <h3 class="feat-title">VIN Fitment &amp; Motors Compliance</h3>
            <p class="muted feat-desc">
              Built-in NHTSA VIN decoder, cached eBay Taxonomy compatibility values, OE/Hollander part fields, and US Parts &amp; Accessories condition &amp; returns checks.
            </p>
          </div>
          <div class="polaris-card polaris-card-pad">
            <h3 class="feat-title">Automatic Sold-Order Protection</h3>
            <p class="muted feat-desc">
              Background sync checks eBay Fulfillment orders every 10 minutes and blocks overselling on ended or relisted used parts automatically.
            </p>
          </div>
          <div class="polaris-card polaris-card-pad">
            <h3 class="feat-title">Approval-First Safety &amp; 1-Click Revert</h3>
            <p class="muted feat-desc">
              Daily workspace caps, instant kill switch, live eBay API quota meter, field-by-field change diffs, and 1-click revert on listing edits.
            </p>
          </div>
        </section>
      </main>

      <footer class="landing-footer muted">
        <div class="landing-inner" style="display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 10px;">
          <span>eBay Manager · Used Auto Parts Console</span>
          <div style="display: flex; gap: 14px; align-items: center; flex-wrap: wrap;">
            <a routerLink="/privacy" style="text-decoration: none;">Privacy Policy</a>
            <a routerLink="/terms" style="text-decoration: none;">Terms of Service</a>
            <span>AES-256-GCM · Row-Level Tenant Security</span>
          </div>
        </div>
      </footer>
    </div>
  `,
  styles: [`
    .landing-root {
      min-height: 100vh;
      display: flex;
      flex-direction: column;
      background: radial-gradient(900px 420px at 50% -60px, var(--accent-soft), transparent 70%), var(--bg-canvas);
      color: var(--text-primary);
    }
    .landing-inner {
      width: 100%;
      max-width: 1080px;
      margin: 0 auto;
      padding: 0 20px;
    }
    .landing-nav {
      position: sticky;
      top: 0;
      z-index: 20;
      background: var(--bg-topbar);
      backdrop-filter: blur(12px);
      border-bottom: 1px solid var(--border-hairline);
    }
    .landing-nav-row {
      height: 60px;
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 12px;
    }
    .landing-nav-actions {
      display: flex;
      align-items: center;
      gap: 8px;
    }
    .landing-hero {
      text-align: center;
      padding: 56px 0 40px;
      max-width: 760px;
      margin: 0 auto;
    }
    .landing-title {
      margin: 0 0 14px;
      font-size: clamp(28px, 4.5vw, 44px);
      line-height: 1.12;
      letter-spacing: -0.03em;
      font-weight: 800;
    }
    .landing-subtitle {
      margin: 0 auto 24px;
      font-size: 15.5px;
      line-height: 1.6;
      color: var(--text-secondary);
      max-width: 640px;
    }
    .landing-cta-row {
      display: flex;
      justify-content: center;
      flex-wrap: wrap;
      gap: 10px;
      margin-bottom: 18px;
    }
    .landing-cta-lg {
      height: 42px;
      padding: 0 20px;
      font-size: 14px;
      font-weight: 600;
    }
    .landing-trust {
      display: flex;
      justify-content: center;
      flex-wrap: wrap;
      gap: 8px;
      font-size: 12.5px;
    }
    .landing-steps {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(250px, 1fr));
      gap: 12px;
    }
    .landing-features {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(240px, 1fr));
      gap: 14px;
      margin-bottom: 48px;
    }
    .feat-title {
      margin: 0 0 6px;
      font-size: 15px;
      font-weight: 750;
      color: var(--text-primary);
    }
    .feat-desc {
      margin: 0;
      font-size: 13.5px;
      line-height: 1.6;
      color: var(--text-secondary);
    }
    .landing-footer {
      margin-top: auto;
      border-top: 1px solid var(--border-hairline);
      padding: 18px 0;
      font-size: 12px;
    }
    @media (max-width: 640px) {
      .landing-inner { padding: 0 14px; }
      .landing-hero { padding: 36px 0 28px; }
      .landing-subtitle { font-size: 14.5px; }
      .landing-cta-row { flex-direction: column; align-items: stretch; }
      .landing-cta-lg { width: 100%; }
      .brand-sub { display: none; }
      .landing-nav-actions .btn { padding: 0 10px; font-size: 12.5px; height: 32px; }
    }
  `]
})
export class LandingComponent implements OnInit {
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  readonly theme = inject(ThemeService);

  registrationEnabled = signal(true);

  async ngOnInit(): Promise<void> {
    if (this.auth.isAuthenticated() || await this.auth.tryRefresh()) {
      await this.router.navigateByUrl('/overview', { replaceUrl: true });
      return;
    }

    try {
      const cfg = await this.auth.getRegistrationConfig();
      this.registrationEnabled.set(cfg.registrationEnabled);
    } catch {
      this.registrationEnabled.set(true);
    }
  }
}
