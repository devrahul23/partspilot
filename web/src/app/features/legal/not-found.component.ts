import { Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { AuthService } from '../../core/services/auth.service';

@Component({
  selector: 'app-not-found',
  standalone: true,
  imports: [RouterLink],
  template: `
    <div class="linear-auth-bg">
      <div class="polaris-card polaris-card-pad" style="max-width: 440px; width: 100%; text-align: center;">
        <div class="pill warn" style="margin-bottom: 12px;">404 · Not Found</div>
        <h1 style="margin: 0 0 8px; font-size: 22px;">Page not found</h1>
        <p class="muted" style="margin: 0 0 20px; font-size: 13.5px;">
          The page you tried to open doesn't exist or was moved.
        </p>
        <div style="display: flex; justify-content: center; gap: 8px; flex-wrap: wrap;">
          <a class="btn accent" [routerLink]="auth.isAuthenticated() ? '/overview' : '/'">
            {{ auth.isAuthenticated() ? 'Go to Dashboard' : 'Back to Home' }}
          </a>
          @if (!auth.isAuthenticated()) {
            <a class="btn" routerLink="/login">Sign In</a>
          }
        </div>
      </div>
    </div>
  `
})
export class NotFoundComponent {
  readonly auth = inject(AuthService);
}
