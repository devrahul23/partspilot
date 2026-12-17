import { Injectable, computed, signal } from '@angular/core';

@Injectable({ providedIn: 'root' })
export class LoadingBarService {
  private readonly pendingCount = signal(0);
  readonly active = computed(() => this.pendingCount() > 0);

  start(): void {
    this.pendingCount.update(c => c + 1);
  }

  end(): void {
    this.pendingCount.update(c => Math.max(0, c - 1));
  }
}

export interface ConfirmDialogOptions {
  title: string;
  message: string;
  confirmLabel?: string;
  cancelLabel?: string;
  danger?: boolean;
}

@Injectable({ providedIn: 'root' })
export class ConfirmDialogService {
  private resolver: ((accepted: boolean) => void) | null = null;
  readonly state = signal<ConfirmDialogOptions | null>(null);

  ask(options: ConfirmDialogOptions): Promise<boolean> {
    if (this.resolver) {
      this.resolver(false);
    }
    this.state.set({
      confirmLabel: options.confirmLabel ?? 'Yes, Continue',
      cancelLabel: options.cancelLabel ?? 'No, Cancel',
      danger: options.danger ?? false,
      ...options
    });
    return new Promise<boolean>((resolve) => {
      this.resolver = resolve;
    });
  }

  resolve(accepted: boolean): void {
    const fn = this.resolver;
    this.resolver = null;
    this.state.set(null);
    fn?.(accepted);
  }
}

export interface LightboxState {
  images: string[];
  index: number;
  caption?: string;
}

@Injectable({ providedIn: 'root' })
export class LightboxService {
  readonly state = signal<LightboxState | null>(null);

  open(images: string[], startIndex = 0, caption?: string): void {
    const clean = images.map(u => u.trim()).filter(Boolean);
    if (clean.length === 0) return;
    const idx = Math.max(0, Math.min(startIndex, clean.length - 1));
    this.state.set({ images: clean, index: idx, caption });
  }

  next(): void {
    this.state.update(s => {
      if (!s || s.images.length <= 1) return s;
      return { ...s, index: (s.index + 1) % s.images.length };
    });
  }

  prev(): void {
    this.state.update(s => {
      if (!s || s.images.length <= 1) return s;
      return { ...s, index: (s.index - 1 + s.images.length) % s.images.length };
    });
  }

  close(): void {
    this.state.set(null);
  }
}
