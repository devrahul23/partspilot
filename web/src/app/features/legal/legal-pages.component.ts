import { Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ThemeService } from '../../core/services/theme.service';

@Component({
  selector: 'app-privacy-policy',
  standalone: true,
  imports: [RouterLink],
  template: `
    <div class="legal-page">
      <div class="legal-inner">
        <div class="legal-top">
          <a routerLink="/" class="btn sm">← Back to eBay Manager</a>
          <button type="button" class="theme-toggle" (click)="theme.toggle()">
            {{ theme.theme() === 'light' ? 'Dark' : 'Light' }}
          </button>
        </div>

        <article class="polaris-card polaris-card-pad legal-doc">
          <div class="pill info" style="margin-bottom: 10px;">eBay Developer &amp; Seller Privacy Compliance</div>
          <h1>Privacy Policy</h1>
          <p class="muted" style="margin-top: 4px;">Effective Date: December 2026 · eBay Manager (Used Auto Parts Console)</p>

          <h2>1. Information We Collect</h2>
          <p>
            When you create a workspace and connect an eBay seller account, we store your workspace name, work email address,
            salted PBKDF2 password hash, encrypted eBay OAuth refresh token, and synchronized eBay Motors listing metadata
            (titles, SKUs, pricing, quantities, images, fitment, and order status) needed to operate the platform.
          </p>

          <h2>2. How We Protect eBay Credentials &amp; Tenant Data</h2>
          <ul>
            <li><strong>AES-256-GCM Encryption:</strong> eBay OAuth refresh tokens are envelope-encrypted at rest and never exposed to client browsers.</li>
            <li><strong>SQL Row-Level Security (RLS):</strong> Every seller workspace is isolated at the database engine layer via server-derived tenant claims.</li>
            <li><strong>Short-Lived Sessions:</strong> Access JWTs are kept strictly in memory with httpOnly rotating refresh cookies.</li>
          </ul>

          <h2>3. eBay API Usage &amp; Scope Limitations</h2>
          <p>
            We request only the eBay OAuth scopes required to read/sync listings, create/edit/delist/relist auto parts,
            check sold fulfillment orders, retrieve category/fitment metadata, and submit Seller Hub feeds on your explicit instruction.
            We never sell or share seller inventory data with third parties.
          </p>

          <h2>4. Data Export, Disconnection &amp; Account Deletion</h2>
          <p>
            You may disconnect your eBay seller account at any time under <strong>eBay Account</strong>, export all workspace data as CSV,
            or permanently delete and anonymize your workspace under <strong>Settings</strong>. We also support automated
            <strong>eBay Marketplace Account Deletion</strong> webhook notifications.
          </p>

          <div style="margin-top: 20px; padding-top: 14px; border-top: 1px solid var(--border-hairline); display: flex; gap: 12px; flex-wrap: wrap;">
            <a routerLink="/terms">Terms of Service</a>
            <a routerLink="/login">Sign In</a>
          </div>
        </article>
      </div>
    </div>
  `,
  styles: [`
    .legal-page { min-height: 100vh; background: var(--bg-canvas); padding: 28px 16px 48px; }
    .legal-inner { max-width: 780px; margin: 0 auto; }
    .legal-top { display: flex; justify-content: space-between; align-items: center; margin-bottom: 16px; }
    .legal-doc h1 { margin: 0; font-size: 26px; letter-spacing: -0.025em; }
    .legal-doc h2 { margin: 20px 0 6px; font-size: 16px; }
    .legal-doc p, .legal-doc li { color: var(--text-secondary); line-height: 1.65; }
    .legal-doc ul { padding-left: 20px; margin: 6px 0; }
  `]
})
export class PrivacyPolicyComponent {
  readonly theme = inject(ThemeService);
}

@Component({
  selector: 'app-terms-of-service',
  standalone: true,
  imports: [RouterLink],
  template: `
    <div class="legal-page">
      <div class="legal-inner">
        <div class="legal-top">
          <a routerLink="/" class="btn sm">← Back to eBay Manager</a>
          <button type="button" class="theme-toggle" (click)="theme.toggle()">
            {{ theme.theme() === 'light' ? 'Dark' : 'Light' }}
          </button>
        </div>

        <article class="polaris-card polaris-card-pad legal-doc">
          <div class="pill neutral" style="margin-bottom: 10px;">Platform Terms</div>
          <h1>Terms of Service</h1>
          <p class="muted" style="margin-top: 4px;">Effective Date: December 2026 · eBay Manager (Used Auto Parts Console)</p>

          <h2>1. Seller Responsibility</h2>
          <p>
            You are responsible for the accuracy of your eBay Motors listings, OEM part numbers, vehicle compatibility fitment,
            condition descriptions, pricing, and compliance with eBay User Agreements and Parts &amp; Accessories policies.
          </p>

          <h2>2. Approval-First Operations &amp; Safety Caps</h2>
          <p>
            eBay Manager provides daily per-action safety caps, kill switches, and approval-first relist previews to help prevent
            accidental bulk mutations. You may adjust safety caps anytime under Workspace Settings.
          </p>

          <h2>3. Workspace Access &amp; eBay Store Ownership</h2>
          <p>
            Each active eBay seller account may link to one active workspace at a time. Workspace Owners are responsible for
            managing Operator team member accounts and revoking access when staff leave.
          </p>

          <h2>4. Service Availability</h2>
          <p>
            Listing operations depend on third-party eBay APIs and rate limits. Ambiguous eBay timeouts are automatically paused
            for reconciliation to avoid unintended duplicate listings.
          </p>

          <div style="margin-top: 20px; padding-top: 14px; border-top: 1px solid var(--border-hairline); display: flex; gap: 12px; flex-wrap: wrap;">
            <a routerLink="/privacy">Privacy Policy</a>
            <a routerLink="/login">Sign In</a>
          </div>
        </article>
      </div>
    </div>
  `,
  styles: [`
    .legal-page { min-height: 100vh; background: var(--bg-canvas); padding: 28px 16px 48px; }
    .legal-inner { max-width: 780px; margin: 0 auto; }
    .legal-top { display: flex; justify-content: space-between; align-items: center; margin-bottom: 16px; }
    .legal-doc h1 { margin: 0; font-size: 26px; letter-spacing: -0.025em; }
    .legal-doc h2 { margin: 20px 0 6px; font-size: 16px; }
    .legal-doc p { color: var(--text-secondary); line-height: 1.65; }
  `]
})
export class TermsOfServiceComponent {
  readonly theme = inject(ThemeService);
}
