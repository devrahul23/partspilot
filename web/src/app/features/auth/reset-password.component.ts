import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { AuthService } from '../../core/services/auth.service';

@Component({
  selector: 'app-reset-password',
  standalone: true,
  imports: [FormsModule, RouterLink],
  template: `
    <div class="linear-auth-bg">
      <div class="linear-auth-box" style="max-width: 420px;">
        <div style="text-align: center; margin-bottom: 10px;">
          <a routerLink="/login" class="muted" style="font-size: 12px; text-decoration: none;">← Back to Sign In</a>
        </div>

        <div class="linear-auth-logo">
          <div class="brand-glyph" style="width: 38px; height: 38px; border-radius: 10px;">
            <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">
              <rect x="3" y="11" width="18" height="11" rx="2" ry="2" />
              <path d="M7 11V7a5 5 0 0 1 10 0v4" />
            </svg>
          </div>
          <h1>Choose a new password</h1>
          <p>Enter a strong password (minimum 8 characters) for your eBay Manager account.</p>
        </div>

        <div class="polaris-card polaris-card-pad">
          @if (done()) {
            <div class="banner ok" style="margin-bottom: 14px;">
              <strong>Password updated!</strong> Your old sessions were signed out for security.
            </div>
            <a routerLink="/login" class="btn accent" style="width: 100%; height: 38px; justify-content: center;">
              Sign In with New Password →
            </a>
          } @else if (!token) {
            <div class="banner danger" style="margin-bottom: 14px;">
              This password reset link is missing a token. Please request a fresh link.
            </div>
            <a routerLink="/login" class="btn" style="width: 100%; justify-content: center;">Back to Sign In</a>
          } @else {
            <form (ngSubmit)="submit()">
              <div class="field">
                <label for="newPwd">New password</label>
                <input
                  id="newPwd"
                  type="password"
                  [(ngModel)]="newPassword"
                  name="newPwd"
                  autocomplete="new-password"
                  placeholder="At least 8 characters"
                  minlength="8"
                  required
                />
              </div>

              <div class="field">
                <label for="confirmPwd">Confirm new password</label>
                <input
                  id="confirmPwd"
                  type="password"
                  [(ngModel)]="confirmPassword"
                  name="confirmPwd"
                  autocomplete="new-password"
                  placeholder="Re-enter your new password"
                  minlength="8"
                  required
                />
              </div>

              @if (error()) {
                <div class="banner danger" style="margin-bottom: 12px;">{{ error() }}</div>
              }

              <button type="submit" class="btn accent" style="width: 100%; height: 38px;" [disabled]="loading()">
                {{ loading() ? 'Resetting password...' : 'Save New Password' }}
              </button>
            </form>
          }
        </div>
      </div>
    </div>
  `
})
export class ResetPasswordComponent implements OnInit {
  private readonly auth = inject(AuthService);
  private readonly route = inject(ActivatedRoute);

  token = '';
  newPassword = '';
  confirmPassword = '';
  loading = signal(false);
  done = signal(false);
  error = signal<string | null>(null);

  ngOnInit(): void {
    this.token = this.route.snapshot.queryParamMap.get('token') ?? '';
  }

  async submit(): Promise<void> {
    this.error.set(null);
    if (this.newPassword.length < 8) {
      this.error.set('Password must be at least 8 characters long.');
      return;
    }
    if (this.newPassword !== this.confirmPassword) {
      this.error.set('Passwords do not match.');
      return;
    }

    this.loading.set(true);
    try {
      await this.auth.resetPassword(this.token, this.newPassword);
      this.done.set(true);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail
        ?? 'This reset link is invalid or has expired.';
      this.error.set(detail);
    } finally {
      this.loading.set(false);
    }
  }
}
