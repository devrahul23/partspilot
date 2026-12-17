import { Injectable, computed, inject, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Router } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { ForgotPasswordResponse, LoginResponse, RegistrationConfigDto } from '../models/relister.models';

export const API_BASE_URL = '/api/v1';

/**
 * Keeps access token strictly in memory (no localStorage) per v0.4 Section 6.3.
 * Refresh tokens are stored in httpOnly cookies managed by the API.
 */
@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);

  private readonly sessionSignal = signal<LoginResponse | null>(null);
  private refreshInFlight: Promise<boolean> | null = null;

  readonly session = this.sessionSignal.asReadonly();
  readonly isAuthenticated = computed(() => this.sessionSignal() !== null);
  readonly accessToken = computed(() => this.sessionSignal()?.accessToken ?? null);

  async getRegistrationConfig(): Promise<RegistrationConfigDto> {
    return firstValueFrom(
      this.http.get<RegistrationConfigDto>(`${API_BASE_URL}/auth/registration-config`)
    );
  }

  async login(email: string, password: string): Promise<LoginResponse> {
    const resp = await firstValueFrom(
      this.http.post<LoginResponse>(
        `${API_BASE_URL}/auth/login`,
        { email, password },
        { withCredentials: true }
      )
    );
    this.sessionSignal.set(resp);
    return resp;
  }

  async register(
    workspaceName: string,
    email: string,
    password: string,
    inviteCode?: string
  ): Promise<LoginResponse> {
    const resp = await firstValueFrom(
      this.http.post<LoginResponse>(
        `${API_BASE_URL}/auth/register`,
        { workspaceName, email, password, inviteCode: inviteCode?.trim() || null },
        { withCredentials: true }
      )
    );
    this.sessionSignal.set(resp);
    return resp;
  }

  async forgotPassword(email: string): Promise<ForgotPasswordResponse> {
    return firstValueFrom(
      this.http.post<ForgotPasswordResponse>(`${API_BASE_URL}/auth/forgot-password`, { email })
    );
  }

  async resetPassword(token: string, newPassword: string): Promise<{ message: string }> {
    return firstValueFrom(
      this.http.post<{ message: string }>(`${API_BASE_URL}/auth/reset-password`, { token, newPassword })
    );
  }

  async changePassword(currentPassword: string, newPassword: string): Promise<{ message: string }> {
    return firstValueFrom(
      this.http.post<{ message: string }>(`${API_BASE_URL}/auth/change-password`, { currentPassword, newPassword })
    );
  }

  async changeEmail(newEmail: string, currentPassword: string): Promise<LoginResponse> {
    const resp = await firstValueFrom(
      this.http.post<LoginResponse>(
        `${API_BASE_URL}/auth/change-email`,
        { newEmail, currentPassword },
        { withCredentials: true }
      )
    );
    this.sessionSignal.set(resp);
    return resp;
  }

  tryRefresh(): Promise<boolean> {
    if (this.refreshInFlight) {
      return this.refreshInFlight;
    }

    this.refreshInFlight = (async () => {
      try {
        const resp = await firstValueFrom(
          this.http.post<LoginResponse>(`${API_BASE_URL}/auth/refresh`, {}, { withCredentials: true })
        );
        this.sessionSignal.set(resp);
        return true;
      } catch {
        this.sessionSignal.set(null);
        return false;
      } finally {
        this.refreshInFlight = null;
      }
    })();

    return this.refreshInFlight;
  }

  async logout(): Promise<void> {
    try {
      await firstValueFrom(
        this.http.post(`${API_BASE_URL}/auth/logout`, {}, { withCredentials: true })
      );
    } finally {
      this.sessionSignal.set(null);
      await this.router.navigateByUrl('/login');
    }
  }
}
