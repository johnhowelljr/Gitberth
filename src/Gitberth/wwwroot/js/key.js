// The sign-in's other half (AdminAuthService.Keyed): a key in the storage of Gitberth's own address, which the browser gives
// no other site, nor an app published on another port of this host, as it gives them Gitberth's cookie. The live
// connection sends it (LiveKey), and so does a backup's upload; the sign-in's hand-off page puts it there. Loaded after
// blazor.web.js, which waits for it (autostart="false").
(() => {
    const keyName = 'gitberth.key', idName = 'gitberth.key-id';
    const read = name => {
        try {
            return localStorage.getItem(name);
        } catch {
            return null;
        }
    };
    const g = window.gitberth = window.gitberth || {};
    g.liveKey = () => read(keyName) || '';
    g.forgetKey = () => {
        try {
            localStorage.removeItem(keyName);
            localStorage.removeItem(idName);
        } catch {
        }
    };
    const blocked = () => document.getElementById('gb-storage-blocked')?.removeAttribute('hidden');

    // The hand-off after a sign-in: the key into this address's storage, then on to where the sign-in was going. A browser
    // that keeps nothing for this site is told so, and goes nowhere: without the key no page of Gitberth's would work.
    const handOff = document.getElementById('gb-signed-in');
    if (handOff) {
        let kept = false;
        try {
            localStorage.setItem(keyName, handOff.dataset.key);
            localStorage.setItem(idName, handOff.dataset.id);
            kept = localStorage.getItem(keyName) === handOff.dataset.key;
        } catch {
        }
        if (!kept) blocked();
        // Two-step sign-in just set up: the page shows its recovery codes first, and goes on when they're saved.
        else if (handOff.dataset.hold) document.getElementById('gb-continue')?.addEventListener('click', () => location.replace(handOff.dataset.next));
        else location.replace(handOff.dataset.next);
        return;
    }
    // The sign-in page says so first, when this browser keeps nothing for this site.
    if (document.getElementById('gb-storage-blocked')) {
        try {
            localStorage.setItem(keyName + '.check', '1');
            localStorage.removeItem(keyName + '.check');
        } catch {
            blocked();
        }
    }
    if (!window.Blazor) return;
    // An interactive page of a sign-in this browser holds no key for (its storage was cleared, the cookie came from elsewhere,
    // or a restore made an older sign-in good again): sign in here again, rather than a page whose live connection is
    // refused. Only an interactive page says the key's name; the sign-in page, which makes a new key, never sends on.
    const wanted = document.querySelector('meta[name="gitberth-key"]')?.content;
    if (wanted && document.getElementById('gb-splash') && read(idName) !== wanted) {
        location.replace('login?ReturnUrl=' + encodeURIComponent(location.pathname + location.search + location.hash));
        return;
    }
    Blazor.start({ circuit: { configureSignalR: builder => builder.withUrl('_blazor', { accessTokenFactory: () => g.liveKey() }) } });
})();
