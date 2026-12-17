import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { EbayAccountDto } from '../models/relister.models';
import { AuthService } from './auth.service';
import { RelisterApiService } from './relister-api.service';

@Injectable({ providedIn: 'root' })
export class EbayStatusService {
  private readonly auth = inject(AuthService);
  private readonly api = inject(RelisterApiService);

  readonly account = signal<EbayAccountDto | null>(null);
  readonly loaded = signal(false);

  readonly isConnected = computed(() => this.account()?.status === 'Active');
  readonly isDisconnected = computed(() => this.loaded() && !this.isConnected());

  constructor() {
    effect(() => {
      if (this.auth.isAuthenticated()) {
        void this.refresh();
      } else {
        this.account.set(null);
        this.loaded.set(false);
      }
    });
  }

  async refresh(): Promise<void> {
    if (!this.auth.isAuthenticated()) {
      this.account.set(null);
      this.loaded.set(false);
      return;
    }

    try {
      const acc = await firstValueFrom(this.api.getEbayAccount());
      this.account.set(acc);
    } catch {
      this.account.set(null);
    } finally {
      this.loaded.set(true);
    }
  }

  setAccount(acc: EbayAccountDto | null): void {
    this.account.set(acc);
    this.loaded.set(true);
  }
}
