// ══════════════════════════════════════════════════════════════════════════════
//  audio.js  （多状态隔离 & 流式就绪版）
//  放置于 Browser 项目的 wwwroot/audio.js
// ══════════════════════════════════════════════════════════════════════════════

let _audio = null;
let _onProgress = null;
let _onEnded    = null;
let _onError    = null;
let _onCanPlay  = null;

// 播放会话隔离与状态标记
let _playSeq        = 0;
let _readyNotified  = false;
let _hasSource      = false;
let _gestureHooked  = false;
let _lastProgressTs = 0;

function notifyReady(seq) {
    if (seq !== _playSeq || _readyNotified || !_hasSource) return;
    _readyNotified = true;
    if (_onCanPlay) _onCanPlay();
}

function emitProgress(force) {
    if (!_onProgress || !_audio || !_audio.duration || !isFinite(_audio.duration)) return;
    const now = Date.now();
    if (!force && now - _lastProgressTs < 450) return;
    _lastProgressTs = now;
    _onProgress(_audio.currentTime * 1000, _audio.duration * 1000);
}

function hookGlobalUnlock() {
    if (_gestureHooked || typeof window === "undefined") return;
    _gestureHooked = true;
    const unlock = () => {
        // 首次交互时如已有 AudioContext 则恢复，轻量准备不干扰当前点击
        if (_beepCtx && _beepCtx.state === "suspended") {
            _beepCtx.resume().catch(() => {});
        }
    };
    window.addEventListener("pointerdown", unlock, { passive: true, once: true });
    window.addEventListener("keydown", unlock, { passive: true, once: true });
}

function ensureAudio() {
    hookGlobalUnlock();
    if (_audio) return;
    _audio = new Audio();
    // 不设 crossOrigin：网易 CDN 不返回 CORS 头，设了 anonymous 会导致
    // 浏览器拒绝加载音频（MediaError）；默认 no-cors 模式可正常播放并跟随 302
    _audio.preload = "auto";

    _audio.ontimeupdate = () => {
        emitProgress(false);
    };

    const handleReady = () => {
        notifyReady(_playSeq);
    };

    _audio.oncanplay = handleReady;
    _audio.oncanplaythrough = handleReady;
    _audio.onplaying = () => {
        notifyReady(_playSeq);
        emitProgress(true);
    };

    _audio.onpause = () => {
        emitProgress(true);
    };

    _audio.onended = () => {
        if (_hasSource && _audio.currentTime > 0 && _onEnded) {
            _onEnded();
        }
    };

    _audio.onerror = () => {
        // 彻底忽略 stop 清理 src 引起的空源报错
        if (!_hasSource || !_audio.getAttribute("src")) return;
        const err = _audio.error;
        const msg = err
            ? `MediaError code=${err.code} message=${err.message}`
            : "Unknown audio error";
        if (_onError) _onError(msg);
    };
}

// ─── 导出函数（供 C# JSImport 调用）────────────────────────────────────────

export function audioPlay(url) {
    ensureAudio();
    const seq = ++_playSeq;
    _readyNotified = false;
    _hasSource = true;
    _lastProgressTs = 0;

    _audio.pause();
    _audio.src = url;

    const p = _audio.play();
    if (p && typeof p.then === "function") {
        p.then(() => {
            notifyReady(seq);
        }).catch(e => {
            if (seq !== _playSeq) return;
            if (e && e.name === "AbortError") return;
            if (e && e.name === "NotAllowedError") {
                if (_onError) _onError("AUTOPLAY_BLOCKED: " + e.message);
                return;
            }
            if (_onError) _onError("Play failed: " + (e ? e.message : String(e)));
        });
    }
}

export function audioPause() {
    if (_audio) _audio.pause();
}

export function audioResume() {
    if (!_audio || !_hasSource) return;
    const seq = _playSeq;
    const p = _audio.play();
    if (p && typeof p.then === "function") {
        p.then(() => {
            if (seq === _playSeq) emitProgress(true);
        }).catch(e => {
            if (seq !== _playSeq || (e && e.name === "AbortError")) return;
            if (_onError) _onError("Resume failed: " + (e ? e.message : String(e)));
        });
    }
}

export function audioStop() {
    if (!_audio) return;
    ++_playSeq;
    _readyNotified = false;
    _hasSource = false;
    _lastProgressTs = 0;
    _audio.pause();
    _audio.removeAttribute("src");
    _audio.load();
}

export function audioSeek(ms) {
    if (_audio && isFinite(_audio.duration) && _audio.duration > 0) {
        _audio.currentTime = Math.max(0, Math.min(_audio.duration, ms / 1000));
        emitProgress(true);
    }
}

export function audioSetVolume(v) {
    if (_audio) _audio.volume = Math.max(0, Math.min(1, v));
}

export function audioGetCurrentMs() {
    return _audio ? _audio.currentTime * 1000 : 0;
}

export function audioGetDurationMs() {
    return (_audio && _audio.duration && isFinite(_audio.duration))
        ? _audio.duration * 1000 : 0;
}

export function audioIsPlaying() {
    return _audio ? (_hasSource && !_audio.paused && !_audio.ended) : false;
}

export function audioSetCallbacks(onProgress, onEnded, onError, onCanPlay) {
    _onProgress = onProgress;
    _onEnded    = onEnded;
    _onError    = onError;
    _onCanPlay  = onCanPlay;
    ensureAudio();
}

// ─── 设备反馈（BrowserDeviceService 用，与移动端音效/震动三端一致）────────────

let _beepCtx = null;

// WebAudio 振荡器合成短促提示音（对齐 Android ToneGenerator PropBeep）
export function deviceBeep() {
    deviceTone(880, 120);
}

// 参数化提示音：频率 Hz / 时长 ms（游戏差异化音效，三端一致）
export function deviceTone(freq, ms) {
    try {
        _beepCtx = _beepCtx || new (window.AudioContext || window.webkitAudioContext)();
        if (_beepCtx.state === "suspended") _beepCtx.resume();
        const osc  = _beepCtx.createOscillator();
        const gain = _beepCtx.createGain();
        const dur  = Math.max(0.02, ms / 1000);
        osc.type = "sine";
        osc.frequency.value = freq;
        gain.gain.setValueAtTime(0.15, _beepCtx.currentTime);
        gain.gain.exponentialRampToValueAtTime(0.001, _beepCtx.currentTime + dur);
        osc.connect(gain).connect(_beepCtx.destination);
        osc.start();
        osc.stop(_beepCtx.currentTime + dur);
    } catch (e) { /* 音频上下文被策略拦截时静默 */ }
}

// navigator.vibrate：移动端浏览器有效，桌面浏览器静默无效
export function deviceVibrate(ms) {
    try { if (navigator.vibrate) navigator.vibrate(ms); } catch (e) { }
}

