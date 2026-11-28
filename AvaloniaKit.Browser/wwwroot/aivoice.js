let _onSpeakEnd = null;
let _onPartial = null;
let _onFinal = null;
let _onLevel = null;
let _recognition = null;
let _finalText = "";
let _lastPartial = "";
let _cancelled = false;
let _delivered = false;
let _levelTimer = null;
let _stopFlushTimer = null;

export function aiSetCallbacks(onSpeakEnd, onPartial, onFinal, onLevel) {
    _onSpeakEnd = onSpeakEnd;
    _onPartial = onPartial;
    _onFinal = onFinal;
    _onLevel = onLevel;
}

export function aiSpeak(text, voiceId) {
    try {
        if (!window.speechSynthesis) {
            if (_onSpeakEnd) _onSpeakEnd();
            return;
        }
        window.speechSynthesis.cancel();
        const utter = new SpeechSynthesisUtterance(text);
        utter.lang = "zh-CN";

        if (voiceId === "MSTTS_V110_zhCN_YaoyaoM") {
            utter.pitch = 1.22;
            utter.rate = 1.05;
        } else if (voiceId === "MSTTS_V110_zhCN_KangkangM") {
            utter.pitch = 0.78;
            utter.rate = 0.96;
        } else {
            utter.pitch = 1.02;
            utter.rate = 1.0;
        }

        const voices = window.speechSynthesis.getVoices() || [];
        const zhVoices = voices.filter(v => (v.lang || "").toLowerCase().startsWith("zh"));
        if (zhVoices.length > 0) {
            const matched = zhVoices.find(v => voiceId && v.name.toLowerCase().includes(voiceId.toLowerCase()));
            utter.voice = matched || zhVoices[0];
        }

        utter.onend = () => { if (_onSpeakEnd) _onSpeakEnd(); };
        utter.onerror = () => { if (_onSpeakEnd) _onSpeakEnd(); };
        window.speechSynthesis.speak(utter);
    } catch {
        if (_onSpeakEnd) _onSpeakEnd();
    }
}

export function aiStopSpeak() {
    try {
        if (window.speechSynthesis) window.speechSynthesis.cancel();
    } catch { }
}

export function aiSupportsRecognition() {
    return !!(window.SpeechRecognition || window.webkitSpeechRecognition);
}

function deliverFinalOnce(text) {
    if (_delivered) return;
    _delivered = true;
    clearTimers();
    if (_onFinal) _onFinal(text);
}

export function aiStartListen() {
    const SpeechRec = window.SpeechRecognition || window.webkitSpeechRecognition;
    if (!SpeechRec) {
        if (_onFinal) _onFinal("");
        return;
    }

    aiCancelListen();
    _finalText = "";
    _lastPartial = "";
    _cancelled = false;
    _delivered = false;

    try {
        _recognition = new SpeechRec();
        _recognition.lang = "zh-CN";
        _recognition.continuous = true;
        _recognition.interimResults = true;

        _recognition.onresult = (event) => {
            let interim = "";
            let fin = "";
            for (let i = 0; i < event.results.length; i++) {
                const res = event.results[i];
                if (res.isFinal) fin += res[0].transcript;
                else interim += res[0].transcript;
            }
            _finalText = fin;
            _lastPartial = interim;
            if (_onPartial) _onPartial((_finalText + _lastPartial).trim());
            if (_onLevel) _onLevel(0.48 + Math.random() * 0.42);
        };

        _recognition.onerror = () => {
            const text = _cancelled ? "" : (_finalText + _lastPartial).trim();
            _recognition = null;
            deliverFinalOnce(text);
        };

        _recognition.onend = () => {
            const text = _cancelled ? "" : (_finalText + _lastPartial).trim();
            _recognition = null;
            deliverFinalOnce(text);
        };

        _levelTimer = setInterval(() => {
            if (_onLevel) _onLevel(0.14 + Math.random() * 0.34);
        }, 120);

        _recognition.start();
    } catch {
        _recognition = null;
        deliverFinalOnce("");
    }
}

export function aiStopListen() {
    stopLevelTimer();
    try {
        if (_recognition) _recognition.stop();
    } catch { }

    // 浏览器 SpeechRecognition 松手后常延迟 1.5~3 秒才触发 onend；
    // 若已有文本则在 350ms 后快速交卷，极大降低 Web 端语音输入等待感
    if (_stopFlushTimer) clearTimeout(_stopFlushTimer);
    _stopFlushTimer = setTimeout(() => {
        if (_delivered || _cancelled) return;
        const text = (_finalText + _lastPartial).trim();
        if (text) {
            try { if (_recognition) _recognition.abort(); } catch { }
            _recognition = null;
            deliverFinalOnce(text);
        }
    }, 350);
}

export function aiCancelListen() {
    _cancelled = true;
    clearTimers();
    try {
        if (_recognition) _recognition.abort();
    } catch { }
    _recognition = null;
}

function stopLevelTimer() {
    if (_levelTimer) {
        clearInterval(_levelTimer);
        _levelTimer = null;
    }
    if (_onLevel) _onLevel(0);
}

function clearTimers() {
    stopLevelTimer();
    if (_stopFlushTimer) {
        clearTimeout(_stopFlushTimer);
        _stopFlushTimer = null;
    }
}
