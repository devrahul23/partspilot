import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { AuthService } from '../../core/services/auth.service';
import { ThemeService } from '../../core/services/theme.service';
import { RegistrationConfigDto } from '../../core/models/relister.models';

@Component({
  selector: 'app-login',
  standalone: true,
  imports: [FormsModule, RouterLink],
  template: `
    <div class="linear-auth-bg" style="position: relative;">
      <div style="position: absolute; top: 18px; right: 20px;">
        <button type="button" class="theme-toggle" (click)="theme.toggle()" title="Switch Light / Dark theme">
          {{ theme.theme() === 'light' ? 'Dark' : 'Light' }}
        </button>
      </div>
      <div class="linear-auth-box" style="max-width: 430px;">
        <div style="text-align: center; margin-bottom: 10px;">
          <a routerLink="/" class="muted" style="font-size: 12px; text-decoration: none;">← Back to PartsPilot</a>
        </div>

        <div class="linear-auth-logo">
          <div class="brand-glyph" style="width: 38px; height: 38px; border-radius: 10px;">
            <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">
              <path d="M21 12a9 9 0 0 0-9-9 9.75 9.75 0 0 0-6.74 2.74L3 8" />
              <path d="M3 3v5h5" />
              <path d="M3 12a9 9 0 0 0 9 9 9.75 9.75 0 0 0 6.74-2.74L21 16" />
              <path d="M16 16h5v5" />
            </svg>
          </div>
          <h1>PartsPilot</h1>
          <p>
            {{ mode() === 'forgot'
              ? 'We will email you a secure 30-minute reset link'
              : mode() === 'register'
                ? 'Create your isolated auto-parts workspace in 20 seconds'
                : 'Sign in to your used auto-parts console for eBay Motors' }}
          </p>
        </div>

        <div class="polaris-card polaris-card-pad">
          @if (config().registrationEnabled && mode() !== 'forgot') {
            <div class="auth-tabs" role="tablist">
              <button
                type="button"
                role="tab"
                class="auth-tab"
                [class.active]="mode() === 'login'"
                (click)="switchMode('login')"
              >
                Sign In
              </button>
              <button
                type="button"
                role="tab"
                class="auth-tab"
                [class.active]="mode() === 'register'"
                (click)="switchMode('register')"
              >
                Create Workspace
              </button>
            </div>
          }

          @if (mode() === 'login') {
            <form (ngSubmit)="submitLogin()">
              <div class="field">
                <label for="email">Work email</label>
                <input
                  id="email"
                  type="email"
                  [(ngModel)]="email"
                  name="email"
                  autocomplete="email"
                  placeholder="you@yourautoparts.com"
                  required
                />
              </div>

              <div class="field">
                <div style="display: flex; justify-content: space-between; align-items: center;">
                  <label for="password" style="margin-bottom: 0;">Password</label>
                  <button type="button" class="dev-link" (click)="switchMode('forgot')">Forgot password?</button>
                </div>
                <div class="pwd-input-wrap">
                  <input
                    id="password"
                    [type]="showPassword() ? 'text' : 'password'"
                    [(ngModel)]="password"
                    name="password"
                    autocomplete="current-password"
                    placeholder="Enter your password"
                    required
                  />
                  <button
                    type="button"
                    class="pwd-toggle-btn"
                    (click)="showPassword.update(v => !v)"
                    [attr.aria-label]="showPassword() ? 'Hide password' : 'Show password'"
                  >
                    {{ showPassword() ? 'Hide' : 'Show' }}
                  </button>
                </div>
              </div>

              @if (error()) {
                <div class="banner danger" style="margin-bottom: 12px;">{{ error() }}</div>
              }

              <button type="submit" class="btn accent" style="width: 100%; height: 38px;" [disabled]="loading()">
                {{ loading() ? 'Signing in...' : 'Sign In' }}
              </button>

              @if (config().isDevelopment) {
                <div style="text-align: center; margin-top: 10px;">
                  <button type="button" class="dev-link" (click)="email = 'benzeen@autoparts.local'">
                    Local dev: fill Benzeen workspace email
                  </button>
                </div>
              }
            </form>
          } @else if (mode() === 'forgot') {
            <form (ngSubmit)="submitForgot()">
              <div class="field">
                <label for="forgotEmail">Work email</label>
                <input
                  id="forgotEmail"
                  type="email"
                  [(ngModel)]="email"
                  name="forgotEmail"
                  autocomplete="email"
                  placeholder="you@yourautoparts.com"
                  required
                />
              </div>

              @if (forgotMessage()) {
                <div class="banner ok" style="margin-bottom: 12px;">
                  <div>{{ forgotMessage() }}</div>
                  @if (devResetUrl()) {
                    <div style="margin-top: 8px;">
                      <a [href]="devResetUrl()" class="btn sm accent">Open Local Dev Reset Link →</a>
                    </div>
                  }
                </div>
              }

              @if (error()) {
                <div class="banner danger" style="margin-bottom: 12px;">{{ error() }}</div>
              }

              <button type="submit" class="btn accent" style="width: 100%; height: 38px;" [disabled]="loading()">
                {{ loading() ? 'Sending reset link...' : 'Send Reset Link' }}
              </button>

              <div style="text-align: center; margin-top: 12px;">
                <button type="button" class="dev-link" (click)="switchMode('login')">← Back to Sign In</button>
              </div>
            </form>
          } @else {
            <form (ngSubmit)="submitRegister()">
              <div class="field">
                <label for="workspaceName">Yard / Store name</label>
                <input
                  id="workspaceName"
                  type="text"
                  [(ngModel)]="workspaceName"
                  name="workspaceName"
                  autocomplete="organization"
                  placeholder="e.g. Benzeen Auto Parts"
                  minlength="2"
                  maxlength="100"
                  required
                />
              </div>

              <div class="field">
                <label for="regEmail">Work email</label>
                <input
                  id="regEmail"
                  type="email"
                  [(ngModel)]="email"
                  name="regEmail"
                  autocomplete="email"
                  placeholder="you@yourautoparts.com"
                  required
                />
              </div>

              <div class="field">
                <label for="regPassword">Password <span class="muted" style="font-weight: 400;">(min 8 characters)</span></label>
                <div class="pwd-input-wrap">
                  <input
                    id="regPassword"
                    [type]="showPassword() ? 'text' : 'password'"
                    [(ngModel)]="password"
                    name="regPassword"
                    autocomplete="new-password"
                    placeholder="Create a strong password"
                    minlength="8"
                    required
                  />
                  <button
                    type="button"
                    class="pwd-toggle-btn"
                    (click)="showPassword.update(v => !v)"
                    [attr.aria-label]="showPassword() ? 'Hide password' : 'Show password'"
                  >
                    {{ showPassword() ? 'Hide' : 'Show' }}
                  </button>
                </div>
              </div>

              @if (config().inviteCodeRequired) {
                <div class="field">
                  <label for="inviteCode">Invite code</label>
                  <input
                    id="inviteCode"
                    type="text"
                    [(ngModel)]="inviteCode"
                    name="inviteCode"
                    placeholder="Enter your beta invite code"
                    required
                  />
                </div>
              }

              @if (error()) {
                <div class="banner danger" style="margin-bottom: 12px;">{{ error() }}</div>
              }

              <button type="submit" class="btn accent" style="width: 100%; height: 38px;" [disabled]="loading()">
                {{ loading() ? 'Creating workspace...' : 'Create Free Workspace →' }}
              </button>
            </form>
          }
        </div>

        <p class="muted" style="text-align: center; font-size: 11.5px; margin-top: 14px;">
          Isolated multi-tenant workspace · Next step: 1-click eBay OAuth connection
        </p>
      </div>
    </div>
  `,
  styles: [`
    .auth-tabs {
      display: grid;
      grid-template-columns: 1fr 1fr;
      gap: 4px;
      background: var(--bg-surface-subdued);
      border: 1px solid var(--border-hairline);
      border-radius: 9px;
      padding: 3px;
      margin-bottom: 16px;
    }
    .auth-tab {
      border: 0;
      background: transparent;
      color: var(--text-muted);
      font-family: var(--font-sans);
      font-size: 13px;
      font-weight: 600;
      padding: 7px 10px;
      border-radius: 7px;
      cursor: pointer;
      transition: background 0.14s ease, color 0.14s ease;
    }
    .auth-tab.active {
      background: var(--bg-surface);
      color: var(--text-primary);
      box-shadow: var(--shadow-xs);
    }
    .dev-link {
      background: none;
      border: 0;
      color: var(--text-muted);
      font-size: 11.5px;
      cursor: pointer;
      text-decoration: underline;
    }
    .dev-link:hover {
      color: var(--accent-text);
    }
  `]
})
export class LoginComponent implements OnInit {
  private readonly auth = inject(AuthService);
  readonly theme = inject(ThemeService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);

  mode = signal<'login' | 'register' | 'forgot'>('login');
  showPassword = signal(false);
  config = signal<RegistrationConfigDto>({
    registrationEnabled: true,
    inviteCodeRequired: false,
    isDevelopment: false
  });

  workspaceName = '';
  email = '';
  password = '';
  inviteCode = '';
  loading = signal(false);
  error = signal<string | null>(null);
  forgotMessage = signal<string | null>(null);
  devResetUrl = signal<string | null>(null);

  async ngOnInit(): Promise<void> {
    if (this.auth.isAuthenticated() || await this.auth.tryRefresh()) {
      await this.router.navigateByUrl('/overview', { replaceUrl: true });
      return;
    }

    const routeMode = this.route.snapshot.data['mode'] ?? this.route.snapshot.queryParamMap.get('mode');
    if (routeMode === 'register' || routeMode === 'signup') {
      this.mode.set('register');
    } else if (routeMode === 'forgot') {
      this.mode.set('forgot');
    }

    try {
      const cfg = await this.auth.getRegistrationConfig();
      this.config.set(cfg);
      if (!cfg.registrationEnabled) {
        this.mode.set('login');
      }
    } catch {
      // Fallback to default config if offline
    }
  }

  switchMode(next: 'login' | 'register' | 'forgot'): void {
    this.mode.set(next);
    this.error.set(null);
    this.forgotMessage.set(null);
    this.devResetUrl.set(null);
  }

  async submitForgot(): Promise<void> {
    this.error.set(null);
    this.forgotMessage.set(null);
    this.devResetUrl.set(null);
    this.loading.set(true);
    try {
      const res = await this.auth.forgotPassword(this.email.trim());
      this.forgotMessage.set(res.message);
      this.devResetUrl.set(res.devResetUrl ?? null);
    } catch (err: unknown) {
      this.error.set(this.extractError(err, 'Could not send reset link. Check your email address.'));
    } finally {
      this.loading.set(false);
    }
  }

  async submitLogin(): Promise<void> {
    this.error.set(null);
    this.loading.set(true);
    try {
      await this.auth.login(this.email, this.password);
      await this.router.navigateByUrl('/overview');
    } catch (err: unknown) {
      this.error.set(this.extractError(err, 'Invalid email or password.'));
    } finally {
      this.loading.set(false);
    }
  }

  async submitRegister(): Promise<void> {
    this.error.set(null);
    if (this.workspaceName.trim().length < 2) {
      this.error.set('Please enter your yard or store name (at least 2 characters).');
      return;
    }
    if (this.password.length < 8) {
      this.error.set('Password must be at least 8 characters long.');
      return;
    }

    this.loading.set(true);
    try {
      await this.auth.register(
        this.workspaceName.trim(),
        this.email.trim(),
        this.password,
        this.inviteCode
      );
      await this.router.navigateByUrl('/overview?welcome=1');
    } catch (err: unknown) {
      this.error.set(this.extractError(err, 'Could not create workspace. Please check your details.'));
    } finally {
      this.loading.set(false);
    }
  }

  private extractError(err: unknown, fallback: string): string {
    const body = (err as { error?: { detail?: string; errors?: Record<string, string[]> } })?.error;
    if (body?.detail) {
      return body.detail;
    }
    if (body?.errors) {
      const first = Object.values(body.errors).flat()[0];
      if (first) return first;
    }
    return fallback;
  }
}
