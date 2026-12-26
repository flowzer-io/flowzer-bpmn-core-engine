import { render, screen } from '@testing-library/react';
import { expect, it } from 'vitest';

import { SignInGate } from './SignInGate';

// Testzweck: Vor der Weiterleitung ist die Hilfe bei abgelehnter Anmeldung sichtbar.
it('explains how to proceed when sign-in is rejected', () => {
  render(<SignInGate status="anonymous" />);
  expect(screen.getByRole('button', { name: 'Anmelden' })).toBeVisible();
  expect(screen.getByText(/Anmeldung abgelehnt.*Administration/i)).toBeVisible();
});
