// Makes a pending collector human-verification noticeable when the admin tab is not in front.
let timer = null;
let beepTimer = null;
let originalTitle = null;

function beep() {
    try {
        const context = new (window.AudioContext || window.webkitAudioContext)();
        const tone = context.createOscillator();
        const gain = context.createGain();
        tone.frequency.value = 880;
        gain.gain.value = 0.15;
        tone.connect(gain).connect(context.destination);
        tone.start();
        tone.stop(context.currentTime + 0.35);
        tone.onended = () => context.close();
    } catch {
        // Browsers may block audio until the page has had a user gesture; the title alert still runs.
    }
}

let muted = false;

export function set(pending, state, mute) {
    if (mute !== undefined) muted = !!mute;
    if (pending) {
        if (timer) return;
        originalTitle = document.title;
        let on = false;
        timer = setInterval(() => {
            on = !on;
            document.title = on ? `⚠ VERIFY NOW · ${state}` : originalTitle;
        }, 1000);
        const startedAt = Date.now();
        if (!muted) beep();
        // Matches the server alarm: quiet once the wait is parked (30 minutes); the title keeps blinking.
        beepTimer = setInterval(() => { if (!muted && Date.now() - startedAt < 30 * 60000) beep(); }, 60000);
    } else {
        clear();
    }
}

export function clear() {
    if (timer) clearInterval(timer);
    if (beepTimer) clearInterval(beepTimer);
    timer = beepTimer = null;
    if (originalTitle !== null) document.title = originalTitle;
    originalTitle = null;
}
