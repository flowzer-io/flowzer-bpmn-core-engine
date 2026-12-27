import { useEffect, useState } from 'react';

import { Button } from '@/components/ui/Button';
import { Icon } from '@/components/ui/Icon';
import { useSession } from '@/stores/session';

/**
 * Was zu sehen ist, solange niemand angemeldet ist. Ohne diese Seite liefe die
 * Konsole in eine Reihe abgelehnter Aufrufe und zeigte nur Fehlermeldungen.
 */
export function SignInGate({ status }: { status: 'unknown' | 'anonymous' | 'signed-in' }) {
  const signIn = useSession((state) => state.signIn);
  const sessionError = useSession((state) => state.sessionError);
  const refresh = useSession((state) => state.refresh);
  const [notice] = useState(() => {
    if (window.location.pathname !== '/') return null;
    if (window.location.search === '?signin=denied')
      return 'Die Anmeldung wurde abgebrochen oder nicht erlaubt. Sie können es erneut versuchen.';
    if (window.location.search === '?signin=retry')
      return 'Die Anmeldung konnte nicht abgeschlossen werden. Bitte versuchen Sie es erneut.';
    if (window.location.search === '?signin=rejected')
      return 'Die Anmeldung wurde abgelehnt. Bitte wenden Sie sich an die Administration.';
    return null;
  });

  // Das Kennzeichen weder beim Neuladen noch als returnTo erneut verwenden.
  useEffect(() => {
    if (notice) window.history.replaceState(window.history.state, '', '/');
  }, [notice]);

  if (sessionError) {
    return <div className="grid h-screen place-items-center px-6">
      <div role="alert" className="text-center">
        <p className="mb-4">{sessionError}</p>
        <Button onClick={() => void refresh()}>Erneut prüfen</Button>
      </div>
    </div>;
  }

  if (status === 'unknown') {
    return (
      <div className="grid h-screen place-items-center">
        <p className="text-muted text-sm">Anmeldung wird geprüft …</p>
      </div>
    );
  }

  return (
    <div className="grid h-screen place-items-center px-6">
      <div className="bg-surface border-border shadow-pop w-full max-w-[420px] rounded-[var(--r-lg)] border p-8 text-center">
        <span className="from-accent to-accent-2 mx-auto mb-5 grid h-14 w-14 place-items-center rounded-full bg-gradient-to-br text-accent-ink">
          <Icon name="account_circle" size={30} />
        </span>
        <h1 className="mb-2 text-[20px] font-semibold">Flowzer Console</h1>
        <p className="text-muted mb-6 text-[14px] leading-relaxed">
          Melden Sie sich mit Ihrem Firmenkonto an, um Prozesse, Instanzen und Aufgaben zu sehen.
        </p>
        <Button onClick={() => void signIn()} className="w-full justify-center">
          Anmelden
        </Button>
        {notice && (
          <p role="alert" className="text-muted mt-4 text-sm">
            {notice}
          </p>
        )}
      </div>
    </div>
  );
}
