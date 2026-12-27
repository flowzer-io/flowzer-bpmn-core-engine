import { render, screen } from '@testing-library/react';
import { StrictMode } from 'react';
import { expect, it, vi } from 'vitest';

import { useSession } from '@/stores/session';

import { SignInGate } from './SignInGate';

// Testzweck: Ohne Kennzeichen erscheint auch kein dauerhafter Ablehnungshinweis.
it('omits rejection help before sign-in', () => {
  render(<SignInGate status="anonymous" />);
  expect(screen.getByRole('button', { name: 'Anmelden' })).toBeVisible();
  expect(screen.queryByText(/Administration|abgebrochen/i)).toBeNull();
  expect(screen.queryByRole('alert')).toBeNull();
});

// Testzweck: Beide Hinweise erscheinen einmal ohne neuen Login, bei Abbruch ohne Konfigurationshinweis.
it.each(['rejected', 'denied'])('shows %s help once without restarting sign-in', (marker) => {
  const original = useSession.getState().signIn;
  const signIn = vi.fn(async () => {});
  useSession.setState({ signIn });
  try {
    window.history.replaceState(null, '', `/?signin=${marker}`);
    const view = render(<StrictMode><SignInGate status="unknown" /></StrictMode>);
    view.rerender(<StrictMode><SignInGate status="anonymous" /></StrictMode>);
    const alert = screen.getByRole('alert');
    if (marker === 'denied') {
      expect(alert).toHaveTextContent(/abgebrochen oder nicht erlaubt.*erneut versuchen/i);
      expect(screen.queryByText(/Administration|Konfiguration/i)).toBeNull();
    } else {
      expect(alert).toHaveTextContent(/Anmeldung wurde abgelehnt.*Administration/i);
    }
    expect(window.location.search).toBe('');
    view.unmount();
    render(<SignInGate status="anonymous" />);
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByText(/Administration|abgebrochen/i)).toBeNull();
    expect(signIn).not.toHaveBeenCalled();
  } finally {
    useSession.setState({ signIn: original });
    window.history.replaceState(null, '', '/');
  }
});
