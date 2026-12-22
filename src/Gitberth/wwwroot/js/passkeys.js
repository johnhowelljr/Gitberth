// Passkeys (Security/Passkeys.cs, Security/SignInEndpoints.cs): signing in with one on the sign-in page, and adding one on
// the account page (window.gitberth.addPasskey, called by the page). Browsers offer passkeys only in a secure context:
// https, or localhost. The key names below are key.js's: a passkey's sign-in hands its key over the way the page's does.
(() => {
    const g = window.gitberth = window.gitberth || {};
    const supported = () => window.isSecureContext === true && !!window.PublicKeyCredential && !!navigator.credentials;
    g.passkeysSupported = () => supported();
    // "http" when the page is plain http away from localhost (passkeys never work there), "old" for a browser without them.
    g.passkeysMissing = () => supported() ? '' : (location.protocol === 'http:' && !['localhost', '127.0.0.1', '[::1]'].includes(location.hostname) ? 'http' : 'old');

    const fromB64 = s => {
        const text = atob(s.replace(/-/g, '+').replace(/_/g, '/').padEnd(Math.ceil(s.length / 4) * 4, '='));
        return Uint8Array.from(text, c => c.charCodeAt(0)).buffer;
    };
    const toB64 = buf => btoa(String.fromCharCode(...new Uint8Array(buf))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    const creation = o => PublicKeyCredential.parseCreationOptionsFromJSON ? PublicKeyCredential.parseCreationOptionsFromJSON(o)
        : { ...o, challenge: fromB64(o.challenge), user: { ...o.user, id: fromB64(o.user.id) }, excludeCredentials: (o.excludeCredentials || []).map(c => ({ ...c, id: fromB64(c.id) })) };
    const request = o => PublicKeyCredential.parseRequestOptionsFromJSON ? PublicKeyCredential.parseRequestOptionsFromJSON(o)
        : { ...o, challenge: fromB64(o.challenge), allowCredentials: (o.allowCredentials || []).map(c => ({ ...c, id: fromB64(c.id) })) };
    const json = c => {
        if (typeof c.toJSON === 'function') return c.toJSON();
        const r = c.response, out = {};
        for (const k of ['clientDataJSON', 'attestationObject', 'authenticatorData', 'signature', 'userHandle'])
            if (r[k]) out[k] = toB64(r[k]);
        if (typeof r.getTransports === 'function') out.transports = r.getTransports();
        return { id: c.id, rawId: toB64(c.rawId), type: c.type, authenticatorAttachment: c.authenticatorAttachment, clientExtensionResults: c.getClientExtensionResults(), response: out };
    };
    const post = async (url, body, key) => {
        const headers = { 'Content-Type': 'application/json' };
        if (key) headers['X-Gitberth-Key'] = key;
        const r = await fetch(url, { method: 'POST', headers, body: JSON.stringify(body || {}), credentials: 'same-origin' });
        let data = {};
        try {
            data = await r.json();
        } catch {
        }
        if (!r.ok) throw new Error(data.error || (r.status === 401 ? 'This browser doesn\'t hold this sign-in\'s key: sign in to Gitberth again here.' : `Gitberth answered ${r.status}.`));
        return data;
    };
    const plain = (e, cancelled) => e && e.name === 'NotAllowedError' ? cancelled : e && e.name === 'InvalidStateError' ? 'That passkey was added already.' : (e && e.message) || 'Something went wrong: try again.';

    // The account page: a new passkey for the signed-in person, named. { ok: true } or { error }.
    g.addPasskey = async name => {
        if (!supported()) return { error: 'This browser offers passkeys only when Gitberth is opened over https, or on localhost.' };
        try {
            const o = await post('account/passkeys/options', {}, g.liveKey && g.liveKey());
            const credential = await navigator.credentials.create({ publicKey: creation(o.options) });
            await post('account/passkeys', { ceremony: o.ceremony, credential: json(credential), name }, g.liveKey && g.liveKey());
            return { ok: true };
        } catch (e) {
            return { error: plain(e, 'No passkey was added: it was cancelled, or this device has none to offer.') };
        }
    };

    // The sign-in page: its button where a passkey can be used, or why not.
    const button = document.getElementById('passkey-signin');
    if (!button) return;
    const say = text => {
        const box = document.getElementById('passkey-error');
        if (!box) return;
        box.textContent = text || '';
        box.hidden = !text;
    };
    if (!supported()) {
        if (g.passkeysMissing() === 'http') document.getElementById('passkey-http')?.removeAttribute('hidden');
        return;
    }
    button.hidden = false;
    button.addEventListener('click', async () => {
        say('');
        button.disabled = true;
        try {
            const o = await post('login/passkey/options');
            const credential = await navigator.credentials.get({ publicKey: request(o.options) });
            const done = await post('login/passkey', { ceremony: o.ceremony, credential: json(credential), next: button.dataset.next || '/' });
            let kept = false;
            try {
                localStorage.setItem('gitberth.key', done.key);
                localStorage.setItem('gitberth.key-id', done.id);
                kept = localStorage.getItem('gitberth.key') === done.key;
            } catch {
            }
            if (kept) location.replace(done.next || '/');
            else document.getElementById('gb-storage-blocked')?.removeAttribute('hidden');
        } catch (e) {
            say(plain(e, 'No passkey signed you in: it was cancelled, or this device has none for this Gitberth.'));
        } finally {
            button.disabled = false;
        }
    });
})();
