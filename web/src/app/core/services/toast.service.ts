import { Injectable, signal } from '@angular/core';

export interface ToastMessage {
  id: number;
  kind: 'ok' | 'info' | 'warn' | 'danger';
  title: string;
  detail?: string;
}

@Injectable({ providedIn: 'root' })
export class ToastService {
  private nextId = 1;
  private readonly itemsSignal = signal<ToastMessage[]>([]);
  readonly items = this.itemsSignal.asReadonly();

  show(kind: ToastMessage['kind'], title: string, detail?: string): void {
    const id = this.nextId++;
    this.itemsSignal.update(list => [...list, { id, kind, title, detail }]);
    setTimeout(() => this.dismiss(id), 4500);
  }

  dismiss(id: number): void {
    this.itemsSignal.update(list => list.filter(x => x.id !== id));
  }
}
