import { useRef, useState } from 'react';
import { Badge, Button } from '../../components/ui';
import { removeIosTerrariaResources } from '../../native/bridge';
import type { IosTerrariaResourceKind } from '../../native/models';
import { useLauncher } from '../../state/launcher';
import { useLaunchTransition } from '../launch/transition';
import { IosTerrariaImportButton } from './ios-home';
import './ios-resources.css';

function RemoveResourceConfirmation({ kind }: { kind: IosTerrariaResourceKind }) {
  const { nativeState, closeDialog, notify } = useLauncher();
  const launch = useLaunchTransition();
  const [pending, setPending] = useState(false);
  const [error, setError] = useState('');
  const inFlight = useRef(false);
  const resources = nativeState?.iosResources;
  const present = kind === 'mobile' ? resources?.mobilePresent : resources?.desktopPresent;
  const blocked = !nativeState || nativeState.busy || nativeState.launchBlocked || launch.active;
  const remove = async () => {
    if (blocked || !present || inFlight.current) return;
    inFlight.current = true;
    setPending(true);
    setError('');
    try {
      const result = await removeIosTerrariaResources(kind);
      closeDialog(false);
      notify(
        !result.removed
          ? 'These imported resources were already absent.'
          : kind === 'mobile'
            ? 'Mobile IPA resources removed.'
            : 'Desktop Terraria resources removed.',
      );
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not remove the resources.');
    } finally {
      inFlight.current = false;
      setPending(false);
    }
  };
  return (
    <div className="native-stack">
      {kind === 'desktop' && <p>You will need to import desktop Terraria again before playing.</p>}
      <p>Saves, worlds, characters, mods, settings, and your original source files are kept.</p>
      {!present && !pending && <p role="status">These imported resources are no longer present.</p>}
      {error && <p role="alert">{error}</p>}
      <div className="dialog-actions">
        <Button disabled={pending} onClick={() => closeDialog()}>
          Cancel
        </Button>
        <Button disabled={blocked || pending || !present} onClick={() => void remove()}>
          {pending ? 'Removing…' : 'Confirm removal'}
        </Button>
      </div>
    </div>
  );
}

export function IosTerrariaResources({
  onImportDesktop,
}: {
  onImportDesktop: (kind: 'terraria-steam' | 'terraria-gog') => void;
}) {
  const { nativeState, openDialog } = useLauncher();
  const launch = useLaunchTransition();
  const resources = nativeState?.iosResources;
  const disabled =
    !resources || !nativeState || nativeState.busy || nativeState.launchBlocked || launch.active;
  const confirmRemoval = (kind: IosTerrariaResourceKind) => {
    if (disabled) return;
    openDialog({
      title:
        kind === 'mobile' ? 'Remove mobile IPA resources?' : 'Remove desktop Terraria resources?',
      description:
        kind === 'mobile'
          ? 'Remove the saved mobile IPA preparation. Your desktop Terraria installation is kept.'
          : 'Remove the imported desktop Content and executable. Your mobile IPA preparation is kept.',
      body: <RemoveResourceConfirmation kind={kind} />,
    });
  };
  const desktopSource =
    resources?.desktopSource === 'steam'
      ? 'Steam'
      : resources?.desktopSource === 'gog'
        ? 'GOG / local import'
        : resources?.desktopSource === 'android'
          ? 'Converted Content import'
          : 'Local import';
  const desktopMessage = !resources
    ? 'Reading imported resources…'
    : !resources.desktopPresent
      ? 'Import your complete Terraria 1.4.4.9 installation ZIP, including Terraria.exe and Content.'
      : !resources.desktopContentDetected
        ? 'Imported files are present, but a usable Content directory has not been found.'
        : !resources.desktopExecutablePresent
          ? 'Content was found, but the Windows Terraria executable is missing. Import the complete desktop ZIP.'
          : 'Content and the Windows executable were found. Full resource and executable verification runs when you press Play.';

  return (
    <div className="ios-resource-manager" aria-label="Terraria resource management">
      <article className="ios-resource-card" aria-labelledby="ios-desktop-resources-title">
        <header>
          <h3 id="ios-desktop-resources-title">Desktop Terraria</h3>
          <Badge tone={resources?.desktopContentDetected ? 'green' : ''}>
            {resources?.desktopContentDetected
              ? 'Selected for launch'
              : resources?.desktopPresent
                ? 'Needs attention'
                : 'Not imported'}
          </Badge>
        </header>
        <p role="status">{desktopMessage}</p>
        {resources && (
          <dl className="ios-resource-paths">
            <dt>Import source</dt>
            <dd>{resources.desktopPresent ? desktopSource : 'None'}</dd>
            <dt>{resources.desktopContentDetected ? 'Active Content' : 'Import destination'}</dt>
            <dd>
              <code>{resources.desktopContentPath || resources.desktopPath}</code>
            </dd>
            <dt>Windows executable</dt>
            <dd>
              {resources.desktopExecutablePresent ? (
                <>
                  <span>Found; verified at launch without execution</span>
                  <code>{resources.desktopExecutablePath}</code>
                </>
              ) : (
                'Not found'
              )}
            </dd>
          </dl>
        )}
        <div className="ios-resource-actions">
          <Button disabled={disabled} onClick={() => onImportDesktop('terraria-steam')}>
            Import Steam ZIP
          </Button>
          <Button disabled={disabled} onClick={() => onImportDesktop('terraria-gog')}>
            Import GOG / local ZIP
          </Button>
          <Button
            disabled={disabled || !resources?.desktopPresent}
            onClick={() => confirmRemoval('desktop')}
          >
            Remove desktop resources
          </Button>
        </div>
      </article>
      <article className="ios-resource-card" aria-labelledby="ios-mobile-resources-title">
        <header>
          <h3 id="ios-mobile-resources-title">Mobile IPA resources</h3>
          <Badge>{resources?.mobilePresent ? 'Saved separately' : 'Not imported'}</Badge>
        </header>
        <p>
          Mobile IPA preparation is stored separately. The desktop Content path shown here is used
          for launch.
        </p>
        <p role="status">
          {resources?.mobilePresent
            ? nativeState?.mobileArtworkPrepared && nativeState.mobileMusicChecked
              ? `${nativeState.mobileImages ?? 0} images and ${nativeState.mobileMusicTracks ?? 0} music tracks prepared. ${nativeState.mobileUnresolvedImages ?? 0} image gaps remain.`
              : 'Saved mobile resources are present. You can resume preparation or remove them.'
            : 'You can import a Terraria Mobile 1.4.4.9 (Build 993) IPA for resource preparation.'}
        </p>
        {resources?.mobilePresent && (
          <details>
            <summary>Mobile preparation location</summary>
            <code className="ios-resource-location">{resources.mobilePath}</code>
          </details>
        )}
        <div className="ios-resource-actions">
          <IosTerrariaImportButton pickNew />
          {!!nativeState?.mobileSoundEffects &&
            (!nativeState.mobileArtworkPrepared ||
              !nativeState.mobileMusicChecked ||
              !nativeState.mobileContentChecked) && <IosTerrariaImportButton />}
          <Button
            disabled={disabled || !resources?.mobilePresent}
            onClick={() => confirmRemoval('mobile')}
          >
            Remove mobile IPA resources
          </Button>
        </div>
      </article>
    </div>
  );
}
