(() => {
  const videoEditModal = document.getElementById('videoEditModal');
  if (!videoEditModal) return;

  const videoEditToolBtn = document.getElementById('videoEditToolBtn');
  const videoEditCloseBtn = document.getElementById('videoEditClose');
  const videoEditPreview = document.getElementById('videoEditPreview');
  const videoUploadInput = document.getElementById('videoUploadInput');
  const videoUploadBtn = document.getElementById('videoUploadBtn');
  const videoHistoryRefresh = document.getElementById('videoHistoryRefresh');
  const videoProcessedRefresh = document.getElementById('videoProcessedRefresh');
  const videoOverlayUploadBtn = document.getElementById('videoOverlayUploadBtn');
  const videoOverlayRenameBtn = document.getElementById('videoOverlayRenameBtn');
  const videoOverlayDeleteBtn = document.getElementById('videoOverlayDeleteBtn');
  const videoOverlaySelect = document.getElementById('videoOverlaySelect');
  const videoOverlayInput = document.getElementById('videoOverlayInput');
  const videoOverlayPreview = document.getElementById('videoOverlayPreview');
  const videoStatusText = document.getElementById('videoStatusText');
  const videoStatusBar = document.getElementById('videoStatusBar');
  const videoOriginalsList = document.getElementById('videoOriginalsList');
  const videoProcessedList = document.getElementById('videoProcessedList');
  const videoTimelineStrip = document.getElementById('videoTimelineStrip');
  const videoTimelineCanvas = document.getElementById('videoTimelineCanvas');
  const videoTimelineSegments = document.getElementById('videoTimelineSegments');
  const videoTimelinePlayhead = document.getElementById('videoTimelinePlayhead');
  const videoTimelineOverview = document.getElementById('videoTimelineOverview');
  const videoTimelineOverviewWindow = document.getElementById('videoTimelineOverviewWindow');
  const videoTimelineClips = document.getElementById('videoTimelineClips');
  const videoTimelineAddBtn = document.getElementById('videoTimelineAddBtn');
  const videoTimelineAddMenu = document.getElementById('videoTimelineAddMenu');
  const videoTimelineZoomOut = document.getElementById('videoTimelineZoomOut');
  const videoTimelineZoomIn = document.getElementById('videoTimelineZoomIn');
  const videoTimelineZoomFit = document.getElementById('videoTimelineZoomFit');
  const videoTimelineZoomLabel = document.getElementById('videoTimelineZoomLabel');
  const videoTrimStartLabel = document.getElementById('videoTrimStartLabel');
  const videoTrimEndLabel = document.getElementById('videoTrimEndLabel');
  const videoCurrentTime = document.getElementById('videoCurrentTime');
  const videoDuration = document.getElementById('videoDuration');
  const videoPlayToggle = document.getElementById('videoPlayToggle');
  const videoEditSave = document.getElementById('videoEditSave');
  const videoPreviewStage = videoEditModal.querySelector('.video-preview-stage');
  const videoRotateCw = document.getElementById('videoRotateCw');
  const videoRotateCcw = document.getElementById('videoRotateCcw');
  const videoRotateReset = document.getElementById('videoRotateReset');
  const videoSpeedRange = document.getElementById('videoSpeedRange');
  const videoSpeedValue = document.getElementById('videoSpeedValue');
  const videoFlipH = document.getElementById('videoFlipH');
  const videoFlipV = document.getElementById('videoFlipV');
  const videoFlipReset = document.getElementById('videoFlipReset');
  const videoCropOverlay = document.getElementById('videoCropOverlay');
  const videoCropRect = document.getElementById('videoCropRect');
  const videoAddSegment = document.getElementById('videoAddSegment');
  const videoRemoveSegment = document.getElementById('videoRemoveSegment');
  const videoSegmentsInfo = document.getElementById('videoSegmentsInfo');
  const videoMuteAudio = document.getElementById('videoMuteAudio');
  const videoMuteLabel = document.getElementById('videoMuteLabel');
  const videoResetBtn = document.getElementById('videoResetBtn');
  const videoModeVidcov = document.getElementById('videoModeVidcov');
  const sizeLimitButtons = Array.from(videoEditModal.querySelectorAll('[data-size-limit]'));
  const cropRatioButtons = Array.from(videoEditModal.querySelectorAll('[data-crop-ratio]'));

  const timelinePreviewState = { dirty: true, sourceToken: '', renderTimerId: 0, cleanup: null };

  const byId = id => document.getElementById(id);
  const videoSplitSegment = byId('videoSplitSegment');
  const videoCropZoom = byId('videoCropZoom');
  const videoAudioTrack = byId('videoAudioTrack');
  const videoPlan = byId('videoPlan');
  const videoPlayMontage = byId('videoPlayMontage');
  const videoMontageScrub = byId('videoMontageScrub');
  const videoCancelJob = byId('videoCancelJob');
  const videoResetClip = byId('videoResetClip');
  const videoShowSource = byId('videoShowSource');
  const videoAddPreview = byId('videoAddPreview');
  const videoReturnToEdit = byId('videoReturnToEdit');
  const videoEmptyUpload = byId('videoEmptyUpload');
  const toolButtons = Array.from(videoEditModal.querySelectorAll('[data-tool]'));
  const toolPanels = Array.from(videoEditModal.querySelectorAll('[data-tool-panel]'));
  const clamp = (value, min, max) => Math.min(Math.max(value, min), max);
  const vt = (key, fallback = key) => {
    const value = window.JMAKA_I18N.t(key);
    return value !== key ? value : fallback;
  };
  const minSegment = 0.1;
  const maxSegments = 20;
  const defaultFrame = () => ({ offsetX: 0.5, offsetY: 0.5, zoom: 1 });
  const createClip = duration => ({
    segments: [{ start: 0, end: duration }],
    active: 0, rotateDeg: 0, flipH: false, flipV: false, speed: 1, audioTrack: 0,
    episod: defaultFrame(), vidcov: defaultFrame()
  });
  const defaults = () => ({
    tool: 'trim', outputMode: 'episod', targetSizeMb: 10, muteAudio: false,
    aspect: 16 / 9, overlayTemplateRelativePath: null
  });
  // Only edits in this ordered Map belong to the export. Viewing a file never replaces them.
  const clips = new Map();
  const state = {
    ...defaults(),
    view: 'empty',
    item: null,
    duration: 0,
    timelineZoom: 1,
    timelineStartSec: 0,
    get segments() {
      return timelineDrag?.draft || displayClip()?.segments || [];
    },
    get activeSegmentIndex() {
      return montage?.parts[montage.index].index ?? displayClip()?.active ?? 0;
    }
  };
  let originals = [];
  let processed = [];
  let overlayTemplates = [];
  let timelineDrag = null;
  let timelineOverviewDrag = null;
  let montage = null;
  let pendingSeek = null;
  let scrubResume = null;
  let previewVersion = 0;
  let historyVersion = 0;
  let modalPollingController = null;
  let exportPlan = null;
  let planKey = '';
  let planTimer;
  let planController;
  let sending = false;
  let uploadingTemplate = false;
  const jobKey = `jmaka.video.job:${getBasePath()}`;
  let pendingJob = readPendingJob();
  const busy = () => sending || !!pendingJob;
  const isEditing = () => state.view === 'clip' && !!state.duration;
  const displayClip = () => ['clip', 'montage'].includes(state.view) ? clips.get(state.item?.storedName) : null;
  const findOriginalByStoredName = name => originals.find(item => item.storedName === name);
  const clipDuration = clip => clip.segments.reduce((sum, seg) => sum + (seg.end - seg.start) / clip.speed, 0);
  const totalDuration = () => Array.from(clips.values()).reduce((sum, clip) => sum + clipDuration(clip), 0);

  function formatTime(seconds) {
    const tenths = Math.round(Math.max(0, seconds || 0) * 10);
    const minutes = Math.floor(tenths / 600);
    const whole = Math.floor(tenths / 10) % 60;
    return `${String(minutes).padStart(2, '0')}:${String(whole).padStart(2, '0')}.${tenths % 10}`;
  }

  function buildRequest() {
    const sourceClips = Array.from(clips, ([storedName, clip]) => ({
      storedName,
      segments: clip.segments.map(seg => ({ startSec: seg.start, endSec: seg.end })),
      ...clip[state.outputMode],
      rotateDeg: clip.rotateDeg, flipH: clip.flipH, flipV: clip.flipV, speed: clip.speed,
      audioTrack: findOriginalByStoredName(storedName)?.audioTrackCount === 0 ? -1 : clip.audioTrack
    }));
    const vidcov = state.outputMode === 'vidcov';
    return {
      storedName: sourceClips[0].storedName,
      sourceClips,
      outputAspectRatio: state.aspect,
      outputWidth: vidcov ? 720 : 1280,
      targetSizeMb: vidcov ? 1.5 : state.targetSizeMb,
      muteAudio: vidcov || state.muteAudio,
      encodingMode: vidcov ? 'VIDCOV' : 'BALANCED',
      overlayTemplateRelativePath: state.overlayTemplateRelativePath
    };
  }

  function showPlan(plan) {
    if (state.view === 'result' && state.duration && !busy()) {
      videoPlan.classList.remove('is-error');
      videoPlan.textContent = `${videoEditPreview.videoWidth}×${videoEditPreview.videoHeight} · ${formatTime(state.duration)} · ${formatSizeMb(state.item.size)}`;
      return;
    }
    videoPlan.classList.toggle('is-error', !!plan && !plan.canExport);
    if (!plan) {
      videoPlan.textContent = clips.size ? vt('Расчёт параметров…') : vt('Выберите исходник или загрузите видео');
      return;
    }
    const size = plan.estimatedSizeMb.toFixed(2);
    const profile = plan.profile === 'VIDCOV' ? 'Vidcov' :
      plan.profile === 'BALANCED_LOW_RAM' ? `Episod · ${vt('Экономный режим')}` : 'Episod';
    videoPlan.textContent = plan.canExport
      ? `${profile} · ${plan.width}×${plan.height} · ${plan.fps} ${vt('кадр/с')} · ${plan.hasAudio ? 'AAC' : vt('Без звука')} · ≈ ${size} ${vt('МиБ')}`
      : `${vt(plan.error)} ${plan.error === 'video_size_limit_too_small' ? `${vt('Нужно не менее')} ${(Math.ceil(plan.minimumSizeMb * 10) / 10).toFixed(1)} ${vt('МиБ')}` : ''}`;
  }

  function schedulePlan() {
    const key = clips.size ? JSON.stringify(buildRequest()) : '';
    if (busy() || videoEditModal.hidden || (planKey === key && (exportPlan || planController))) return;
    planKey = key;
    window.clearTimeout(planTimer);
    planController?.abort();
    exportPlan = null;
    showPlan(null);
    if (!key) return;
    const controller = planController = new AbortController();
    planTimer = window.setTimeout(async () => {
      try {
        const response = await fetch(toAbsoluteUrl('video-plan'), {
          method: 'POST', headers: { 'Content-Type': 'application/json' },
          body: key, signal: controller.signal
        });
        if (!response.ok) throw new Error();
        const plan = await response.json();
        if (controller.signal.aborted) return;
        exportPlan = plan;
        showPlan(plan);
      } catch {
        if (!controller.signal.aborted) videoPlan.textContent = vt('Параметры будут проверены перед экспортом');
      } finally {
        if (planController === controller) {
          planController = null;
          renderSaveButton();
        }
      }
    }, 180);
  }

  function renderSaveButton() {
    const form = clips.size % 100;
    const noun = form >= 11 && form <= 14 ? 'клипов' : form % 10 === 1 ? 'клип' : [2, 3, 4].includes(form % 10) ? 'клипа' : 'клипов';
    const summary = clips.size ? ` · ${clips.size} ${vt(noun)} · ${formatTime(totalDuration())}` : '';
    videoEditSave.textContent = vt('Сделать') + summary;
    videoEditSave.disabled = busy() || uploadingTemplate || !clips.size || state.view === 'result' ||
      !!timelineDrag || exportPlan?.canExport === false || Array.from(clips.values()).some(c => !clipDuration(c));
  }

  function waitForPollDelay(ms, signal) {
    return new Promise((resolve, reject) => {
      if (signal && signal.aborted) {
        reject(new DOMException('Polling canceled', 'AbortError'));
        return;
      }
      const onAbort = () => {
        window.clearTimeout(timer);
        reject(new DOMException('Polling canceled', 'AbortError'));
      };
      const timer = window.setTimeout(() => {
        if (signal) signal.removeEventListener('abort', onAbort);
        resolve();
      }, ms);
      if (signal) {
        signal.addEventListener('abort', onAbort, { once: true });
      }
    });
  }

  function formatSizeMb(bytes) {
    const value = Number(bytes || 0);
    if (!Number.isFinite(value) || value <= 0) return '—';
    if (value < 104858) return `${Math.ceil(value / 1024)} ${vt('КиБ')}`;
    return `${(value / (1024 * 1024)).toFixed(1)} ${vt('МиБ')}`;
  }

  function formatEta(seconds) {
    if (!Number.isFinite(seconds) || seconds <= 0) return '00:00';
    const total = Math.max(0, Math.floor(seconds));
    const h = Math.floor(total / 3600);
    const m = Math.floor((total % 3600) / 60);
    const s = total % 60;
    if (h > 0) return `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
    return `${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
  }

  function setStatus(text, percent, options = {}) {
    const indeterminate = !!options.indeterminate;
    if (videoStatusText) videoStatusText.textContent = text || 'Ready';
    if (videoStatusBar) {
      videoStatusBar.classList.toggle('is-indeterminate', indeterminate);
      const pct = Number.isFinite(percent) ? clamp(percent, 0, 100) : 0;
      videoStatusBar.style.width = indeterminate ? '55%' : `${pct}%`;
    }
  }

  function parseProgressPercent(raw) {
    if (typeof raw === 'number' && Number.isFinite(raw)) return clamp(raw, 0, 100);
    const m = String(raw || '').match(/(\d+(?:\.\d+)?)\s*%?/);
    if (!m) return null;
    const value = Number(m[1]);
    return Number.isFinite(value) ? clamp(value, 0, 100) : null;
  }

  function uploadFormWithProgress(url, formData, onProgress, onUploadComplete) {
    return new Promise((resolve, reject) => {
      const xhr = new XMLHttpRequest();
      xhr.open('POST', toAbsoluteUrl(url), true);
      xhr.responseType = 'json';
      xhr.upload.onprogress = (event) => {
        if (!event.lengthComputable || typeof onProgress !== 'function') return;
        onProgress((event.loaded / event.total) * 100);
      };
      xhr.upload.onload = () => {
        if (typeof onUploadComplete === 'function') onUploadComplete();
      };
      xhr.onload = () => {
        const payload = xhr.response || (() => {
          try { return JSON.parse(xhr.responseText || '{}'); } catch { return null; }
        })();
        resolve({ ok: xhr.status >= 200 && xhr.status < 300, status: xhr.status, data: payload });
      };
      xhr.onerror = () => reject(new Error('network error'));
      xhr.send(formData);
    });
  }

  function renderOverlayTemplates() {
    if (!videoOverlaySelect) return;
    const selected = state.overlayTemplateRelativePath || '';
    videoOverlaySelect.innerHTML = '';
    const empty = document.createElement('option');
    empty.value = '';
    empty.textContent = vt('Без шаблона');
    videoOverlaySelect.appendChild(empty);
    overlayTemplates.forEach((item) => {
      const opt = document.createElement('option');
      opt.value = item.relativePath;
      opt.textContent = item.displayName || item.fileName || item.relativePath;
      videoOverlaySelect.appendChild(opt);
    });
    videoOverlaySelect.value = selected;
    renderToolState();
  }

  function getSelectedOverlayTemplate() {
    if (!state.overlayTemplateRelativePath) return null;
    return overlayTemplates.find((x) => x && x.relativePath === state.overlayTemplateRelativePath) || null;
  }

  async function loadOverlayTemplates() {
    if (!videoOverlaySelect || videoEditModal.hidden) return;
    const signal = modalPollingController.signal;
    try {
      const res = await fetch(toAbsoluteUrl('video-overlay-templates'), { cache: 'no-store', signal });
      const data = await res.json();
      if (signal.aborted || !res.ok || !Array.isArray(data)) return;
      overlayTemplates = data;
      if (state.overlayTemplateRelativePath && !overlayTemplates.some((x) => x.relativePath === state.overlayTemplateRelativePath)) {
        state.overlayTemplateRelativePath = null;
      }
      renderOverlayTemplates();
      renderOverlayPreview();
      schedulePlan();
    } catch {
      // keep current state silently
    }
  }

  function normalizeJobStatus(rawStatus) {
    if (typeof rawStatus === 'string') return rawStatus.toUpperCase();
    const enumMap = ['QUEUED', 'RUNNING', 'SUCCEEDED', 'FAILED', 'CANCELED', 'EXPIRED'];
    if (Number.isInteger(rawStatus) && rawStatus >= 0 && rawStatus < enumMap.length) {
      return enumMap[rawStatus];
    }
    return String(rawStatus || '').toUpperCase();
  }

  function renderToolState() {
    const editing = isEditing();
    const clip = displayClip();
    const locked = !editing || busy();
    for (const btn of toolButtons) {
      btn.disabled = locked;
      const active = editing && btn.dataset.tool === state.tool;
      btn.classList.toggle('is-active', active);
      btn.setAttribute('aria-pressed', String(active));
    }
    for (const panel of toolPanels) {
      panel.hidden = !editing || panel.dataset.toolPanel !== state.tool;
      panel.querySelectorAll('button,input').forEach(el => { el.disabled = locked; });
    }
    for (const btn of cropRatioButtons) {
      const [w, h] = btn.dataset.cropRatio.split(':').map(Number);
      const active = Math.abs(state.aspect - w / h) < 0.0001;
      btn.classList.toggle('is-active', active);
      btn.setAttribute('aria-pressed', String(active));
    }
    videoCropOverlay.hidden = locked || state.tool !== 'crop';
    videoPreviewStage.classList.toggle('is-draggable', !locked);
    videoResetBtn.disabled = locked;
    videoResetClip.disabled = locked;
    videoShowSource.hidden = !editing;
    videoReturnToEdit.hidden = !clips.size || state.view === 'clip';
    videoAddPreview.hidden = state.view !== 'library';
    videoAddPreview.disabled = busy();
    videoPlayMontage.disabled = !clips.size;
    videoPlayToggle.disabled = !state.duration;
    videoMontageScrub.hidden = !montage;
    videoEmptyUpload.hidden = !!state.item;
    videoEditPreview.hidden = !state.item;
    const label = { clip: 'Клип', source: 'Исходник', result: 'Результат', library: 'Вне монтажа', montage: 'Монтаж' };
    const position = clip ? ` ${Array.from(clips.keys()).indexOf(state.item.storedName) + 1}` : '';
    const context = byId('videoContext');
    context.textContent = state.item ? `${vt(label[state.view])}${position} · ${state.item.originalName || state.item.storedName}` : vt('Монтаж пуст');
    context.title = context.textContent;
    videoOverlayUploadBtn.disabled = videoOverlaySelect.disabled = (locked && state.view !== 'empty') || busy() || uploadingTemplate;
    videoOverlayDeleteBtn.hidden = videoOverlayRenameBtn.hidden = !state.overlayTemplateRelativePath;
    videoOverlayDeleteBtn.disabled = videoOverlayRenameBtn.disabled = videoOverlaySelect.disabled || !state.overlayTemplateRelativePath;
    videoTimelineAddBtn.disabled = busy() || !!montage;
    renderSegmentControls();
  }

  function renderOverlayPreview() {
    const path = displayClip() && state.overlayTemplateRelativePath;
    videoOverlayPreview.hidden = !path;
    if (!path) videoOverlayPreview.removeAttribute('src');
    else if (videoOverlayPreview.getAttribute('src') !== toAbsoluteUrl(path)) videoOverlayPreview.src = toAbsoluteUrl(path);
  }

  function frameGeometry() {
    const clip = displayClip();
    if (!clip || !videoEditPreview.videoWidth) return null;
    const frame = clip[state.outputMode];
    const swapped = clip.rotateDeg % 180 !== 0;
    const width = swapped ? videoEditPreview.videoHeight : videoEditPreview.videoWidth;
    const height = swapped ? videoEditPreview.videoWidth : videoEditPreview.videoHeight;
    const { width: w, height: h } = videoPreviewStage.getBoundingClientRect();
    const scale = Math.max(w / width, h / height) * frame.zoom;
    return { frame, w, h, fullW: width * scale, fullH: height * scale, scale };
  }

  function renderPlaybackState() {
    if (videoEditModal.hidden) return;
    const clip = displayClip();
    const video = videoEditPreview;
    const nativeAspect = video.videoWidth / video.videoHeight;
    videoPreviewStage.style.setProperty('--video-aspect', String(clip ? state.aspect : nativeAspect || 16 / 9));
    const geometry = frameGeometry();
    if (geometry) {
      const { frame, w, h, fullW, fullH, scale } = geometry;
      const dx = (0.5 - frame.offsetX) * (fullW - w);
      const dy = (0.5 - frame.offsetY) * (fullH - h);
      video.style.width = `${video.videoWidth * scale}px`;
      video.style.height = `${video.videoHeight * scale}px`;
      video.style.transform = `translate(-50%, -50%) translate(${dx}px, ${dy}px) rotate(${clip.rotateDeg}deg) scale(${clip.flipH ? -1 : 1}, ${clip.flipV ? -1 : 1})`;
      videoSpeedRange.value = String(clip.speed);
      videoSpeedValue.textContent = `${clip.speed}×`;
      videoFlipH.classList.toggle('is-active', clip.flipH);
      videoFlipV.classList.toggle('is-active', clip.flipV);
      videoCropZoom.value = String(frame.zoom);
      byId('videoCropZoomValue').value = `${Number(frame.zoom.toFixed(2))}×`;
    } else {
      video.removeAttribute('style');
    }
    if (video.playbackRate !== (clip?.speed ?? 1)) video.playbackRate = clip?.speed ?? 1;
    renderOverlayPreview();
  }

  function dragFrame(event) {
    if (!isEditing() || busy() || !event.isPrimary || event.button !== 0) return;
    const geometry = frameGeometry();
    if (!geometry) return;
    const { frame, w, h, fullW, fullH } = geometry;
    const handle = event.target.dataset.handle;
    const { offsetX, offsetY } = frame;
    let selection;
    videoPreviewStage.classList.add('is-dragging');
    trackPointer(event, e => {
      const dx = e.clientX - event.clientX;
      const dy = e.clientY - event.clientY;
      if (!handle) {
        if (fullW - w > 0.5) frame.offsetX = clamp(offsetX - dx / (fullW - w), 0, 1);
        if (fullH - h > 0.5) frame.offsetY = clamp(offsetY - dy / (fullH - h), 0, 1);
        renderPlaybackState();
        return;
      }
      const left = handle.includes('l');
      const top = handle.includes('t');
      const width = clamp(w + (left ? -dx : dx), Math.max(12, w * frame.zoom / 8), w);
      const height = clamp(h + (top ? -dy : dy), Math.max(12, h * frame.zoom / 8), h);
      const x = left ? w - width : 0;
      const y = top ? h - height : 0;
      selection = { x, y, width, height };
      for (const el of [videoCropRect, videoOverlayPreview]) {
        Object.assign(el.style, { left: `${x}px`, top: `${y}px`, width: `${width}px`, height: `${height}px` });
      }
    }, canceled => {
      videoPreviewStage.classList.remove('is-dragging');
      videoCropRect.removeAttribute('style');
      videoOverlayPreview.removeAttribute('style');
      if (canceled) Object.assign(frame, { offsetX, offsetY });
      else if (selection) {
        const { x, y, width, height } = selection;
        if (width / height >= 0.1 && width / height <= 10) {
          state.aspect = width / height;
          frame.zoom = clamp(Math.min(fullW / width, fullH / height), 1, 8);
          if (fullW - width > 0.5) frame.offsetX = clamp((offsetX * (fullW - w) + x) / (fullW - width), 0, 1);
          if (fullH - height > 0.5) frame.offsetY = clamp((offsetY * (fullH - h) + y) / (fullH - height), 0, 1);
        } else setStatus(vt('Слишком узкая рамка'), 0);
      }
      renderPlaybackState();
      renderToolState();
      schedulePlan();
    });
  }

  function changeClip(change) {
    if (!isEditing() || busy()) return;
    change(displayClip());
    renderPlaybackState();
    renderOutputControls();
    renderToolState();
    updateClipLabels();
    renderPlayhead();
  }

  function resetEdits(all) {
    if (!isEditing() || busy()) return;
    videoEditPreview.pause();
    for (const name of clips.keys()) {
      if (all || name === state.item.storedName) clips.set(name, createClip(findOriginalByStoredName(name).durationSeconds));
    }
    if (all) Object.assign(state, defaults());
    videoEditPreview.currentTime = 0;
    state.timelineZoom = 1;
    state.timelineStartSec = 0;
    renderAll();
    setStatus(vt(all ? 'Правки всех клипов и настройки монтажа сброшены' : 'Правки клипа сброшены'), 0);
  }

  function getTimelineWindowDurationSec() {
    const duration = state.duration || 0;
    if (!duration) return 0;
    return clamp(duration / Math.max(1, state.timelineZoom || 1), Math.min(0.5, duration), duration);
  }

  function clampTimelineStart() {
    const duration = state.duration || 0;
    if (!duration) {
      state.timelineStartSec = 0;
      return;
    }
    const windowDur = getTimelineWindowDurationSec();
    state.timelineStartSec = clamp(state.timelineStartSec || 0, 0, Math.max(0, duration - windowDur));
  }

  function getTimelineWindow() {
    const duration = state.duration || 0;
    const windowDur = getTimelineWindowDurationSec();
    clampTimelineStart();
    const start = clamp(state.timelineStartSec || 0, 0, Math.max(0, duration - windowDur));
    const end = clamp(start + windowDur, 0, duration);
    return { start, end, duration: Math.max(0.0001, end - start) };
  }

  function timelineTimeToX(timeSec, widthPx) {
    const window = getTimelineWindow();
    const rel = (timeSec - window.start) / window.duration;
    return clamp(rel, 0, 1) * widthPx;
  }

  function timelineXToTime(xPx, widthPx) {
    const window = getTimelineWindow();
    const rel = widthPx > 0 ? clamp(xPx / widthPx, 0, 1) : 0;
    return clamp(window.start + rel * window.duration, 0, state.duration || 0);
  }

  function setTimelineZoom(nextZoom, anchorTimeSec = null) {
    const duration = state.duration || 0;
    if (!duration) {
      state.timelineZoom = 1;
      state.timelineStartSec = 0;
      return;
    }
    const minZoom = 1;
    const maxZoom = clamp(duration / Math.min(0.5, duration), 1, 400);
    const prevZoom = clamp(state.timelineZoom || 1, minZoom, maxZoom);
    const prevWindowDur = duration / prevZoom;
    const zoom = clamp(nextZoom, minZoom, maxZoom);
    const nextWindowDur = duration / zoom;
    const anchor = Number.isFinite(anchorTimeSec) ? clamp(anchorTimeSec, 0, duration) : (state.timelineStartSec + prevWindowDur / 2);
    const anchorRel = prevWindowDur > 0 ? (anchor - state.timelineStartSec) / prevWindowDur : 0.5;
    state.timelineZoom = zoom;
    state.timelineStartSec = anchor - anchorRel * nextWindowDur;
    clampTimelineStart();
  }

  function panTimelineBy(deltaSec) {
    state.timelineStartSec += deltaSec;
    clampTimelineStart();
  }

  function renderTimelineOverview() {
    if (!videoTimelineOverview || !videoTimelineOverviewWindow) return;
    const duration = state.duration || 0;
    if (!duration) {
      videoTimelineOverviewWindow.style.left = '0px';
      videoTimelineOverviewWindow.style.width = '100%';
      return;
    }
    const rect = videoTimelineOverview.getBoundingClientRect();
    if (!rect.width) return;
    const window = getTimelineWindow();
    const left = (window.start / duration) * rect.width;
    const width = Math.max(10, (window.duration / duration) * rect.width);
    videoTimelineOverviewWindow.style.left = `${left}px`;
    videoTimelineOverviewWindow.style.width = `${width}px`;
  }

  function renderTimeline() {
    const width = videoTimelineSegments.clientWidth;
    const windowSec = getTimelineWindow();
    videoTimelineSegments.replaceChildren();
    if (width && state.duration && displayClip()) {
      state.segments.forEach((segment, index) => {
        if (segment.end <= windowSec.start || segment.start >= windowSec.end) return;
        const start = timelineTimeToX(segment.start, width);
        const end = timelineTimeToX(segment.end, width);
        const node = document.createElement('div');
        node.className = 'timeline-selection';
        node.classList.toggle('is-active', index === state.activeSegmentIndex);
        node.dataset.index = String(index);
        node.style.left = `${start}px`;
        node.style.width = `${end - start}px`;
        for (const edge of ['start', 'end']) {
          if (!isEditing() || busy() || segment[edge] < windowSec.start || segment[edge] > windowSec.end) continue;
          const handle = document.createElement('span');
          handle.className = `timeline-handle ${edge}`;
          handle.dataset.handle = edge;
          node.appendChild(handle);
        }
        videoTimelineSegments.appendChild(node);
      });
    }
    const active = state.segments[state.activeSegmentIndex] || { start: 0, end: state.duration };
    videoTrimStartLabel.textContent = formatTime(active.start);
    videoTrimEndLabel.textContent = formatTime(active.end);
    videoTimelineZoomLabel.textContent = `${state.timelineZoom.toFixed(1)}×`;
    videoSegmentsInfo.textContent = state.segments.length ? `${state.activeSegmentIndex + 1} / ${state.segments.length}` : '';
    queueFilmstripRender(false);
    renderPlayhead();
    renderTimelineOverview();
    renderSegmentControls();
  }

  function freeInterval() {
    let best = null;
    let previous = 0;
    for (const segment of [...state.segments, { start: state.duration }]) {
      const length = segment.start - previous;
      if (length >= minSegment) {
        const gap = { start: previous, end: segment.start };
        if (videoEditPreview.currentTime >= previous && videoEditPreview.currentTime <= segment.start) return gap;
        if (!best || length > best.end - best.start) best = gap;
      }
      previous = segment.end;
    }
    return best;
  }

  function splitIndex() {
    const time = videoEditPreview.currentTime;
    return state.segments.findIndex(seg => time >= seg.start + minSegment && time <= seg.end - minSegment);
  }

  function renderSegmentControls() {
    const disabled = !isEditing() || busy() || !!timelineDrag;
    const full = state.segments.length >= maxSegments;
    videoSplitSegment.disabled = disabled || full || splitIndex() < 0;
    videoAddSegment.disabled = disabled || full || !freeInterval();
    videoRemoveSegment.disabled = disabled || state.segments.length < 2;
  }

  function editSegments(action) {
    if (!isEditing() || busy() || timelineDrag) return;
    const clip = displayClip();
    const segments = clip.segments;
    if (action === 'remove') {
      if (segments.length < 2) return;
      segments.splice(clip.active, 1);
      clip.active = Math.min(clip.active, segments.length - 1);
    } else {
      if (segments.length >= maxSegments) return;
      if (action === 'split') {
        const index = splitIndex();
        if (index < 0) return;
        const time = videoEditPreview.currentTime;
        const { start, end } = segments[index];
        segments.splice(index, 1, { start, end: time }, { start: time, end });
        clip.active = index + 1;
      } else {
        const gap = freeInterval();
        if (!gap) return;
        segments.push(gap);
        segments.sort((a, b) => a.start - b.start);
        clip.active = segments.indexOf(gap);
      }
    }
    videoEditPreview.pause();
    videoEditPreview.currentTime = segments[clip.active].start;
    finishSegmentEdit();
  }

  function finishSegmentEdit() {
    renderTimeline();
    updateClipLabels();
    schedulePlan();
    renderSaveButton();
  }

  function timelinePointerToTime(clientX) {
    const rect = videoTimelineSegments.getBoundingClientRect();
    return timelineXToTime(clientX - rect.left, rect.width);
  }

  function trackPointer(event, move, finish) {
    const target = event.currentTarget;
    const id = event.pointerId;
    const button = event.button === 1 ? 4 : 1;
    const drag = new AbortController();
    const options = { signal: drag.signal };
    const stop = e => {
      if (drag.signal.aborted || (e.pointerId != null && e.pointerId !== id)) return;
      drag.abort();
      if (target.hasPointerCapture(id)) target.releasePointerCapture(id);
      finish?.(e.type !== 'pointerup' && e.type !== 'pointermove');
    };
    target.setPointerCapture(id);
    target.addEventListener('pointermove', e => {
      if (e.pointerId !== id) return;
      if (!(e.buttons & button)) return stop(e);
      move(e);
    }, options);
    for (const type of ['pointerup', 'pointercancel', 'lostpointercapture']) {
      target.addEventListener(type, stop, options);
    }
    window.addEventListener('blur', stop, options);
    modalPollingController.signal.addEventListener('abort', stop, options);
    event.preventDefault();
  }

  function adjustSegment(segments, index, edge, delta, duration) {
    const original = segments[index];
    const left = segments[index - 1]?.end ?? 0;
    const right = segments[index + 1]?.start ?? duration;
    const { start, end } = original;
    if (edge === 'start') return { start: clamp(start + delta, left, end - minSegment), end };
    if (edge === 'end') return { start, end: clamp(end + delta, start + minSegment, right) };
    const shift = clamp(delta, left - start, right - end);
    return { start: start + shift, end: end + shift };
  }

  function handleTimelinePointerDown(event) {
    if (!event.isPrimary || event.button > 1 || !state.duration || timelineDrag) return;
    const startX = event.clientX;
    const secPerPx = getTimelineWindowDurationSec() / videoTimelineSegments.clientWidth;
    if (event.button === 1 || event.altKey) {
      const initial = state.timelineStartSec;
      trackPointer(event, e => {
        state.timelineStartSec = initial - (e.clientX - startX) * secPerPx;
        clampTimelineStart();
        renderTimeline();
      });
      return;
    }
    if (montage) exitMontage();
    const selection = event.target.closest('.timeline-selection');
    const seek = e => {
      videoEditPreview.currentTime = timelinePointerToTime(e.clientX);
      renderPlayhead();
    };
    videoEditPreview.pause();
    if (!selection || !isEditing() || busy()) {
      seek(event);
      trackPointer(event, seek);
      return;
    }

    const clip = displayClip();
    const index = clip.active = Number(selection.dataset.index);
    const edge = event.target.dataset.handle;
    if (!edge) seek(event);
    const { segments } = clip;
    const draft = segments.slice();
    timelineDrag = { draft };
    renderTimeline();
    renderSaveButton();
    trackPointer(event, e => {
      const delta = (e.clientX - startX) * secPerPx;
      draft[index] = adjustSegment(segments, index, edge, delta, state.duration);
      if (edge) videoEditPreview.currentTime = draft[index][edge];
      else seek(e);
      renderTimeline();
    }, canceled => {
      if (!canceled && displayClip() === clip) clip.segments = draft;
      timelineDrag = null;
      finishSegmentEdit();
    });
  }

  function handleTimelineWheel(event) {
    if (timelineDrag || !state.duration || !videoTimelineStrip) return;
    event.preventDefault();
    const rect = videoTimelineStrip.getBoundingClientRect();
    const x = clamp(event.clientX - rect.left, 0, rect.width);
    const anchor = timelineXToTime(x, rect.width);
    if (event.shiftKey || Math.abs(event.deltaX) > Math.abs(event.deltaY)) {
      const windowDur = getTimelineWindowDurationSec();
      const shiftSec = (windowDur * (event.deltaX || event.deltaY)) / Math.max(1, rect.width);
      panTimelineBy(shiftSec);
    } else {
      const factor = event.deltaY > 0 ? 1 / 1.18 : 1.18;
      setTimelineZoom((state.timelineZoom || 1) * factor, anchor);
    }
    renderTimeline();
  }

  function setOverviewCenterByClientX(clientX) {
    if (!videoTimelineOverview || !state.duration) return;
    const rect = videoTimelineOverview.getBoundingClientRect();
    if (!rect.width) return;
    const x = clamp(clientX - rect.left, 0, rect.width);
    const centerSec = (x / rect.width) * state.duration;
    const half = getTimelineWindowDurationSec() / 2;
    state.timelineStartSec = centerSec - half;
    clampTimelineStart();
    renderTimeline();
  }

  function drawFilmstripPlaceholder() {
    if (!videoTimelineCanvas || !videoTimelineStrip) return;
    const rect = videoTimelineSegments.getBoundingClientRect();
    if (!rect.width || !rect.height) return;
    const canvas = videoTimelineCanvas;
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    const width = Math.floor(rect.width);
    const height = Math.floor(rect.height);
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height;
      timelinePreviewState.dirty = true;
    }
    ctx.clearRect(0, 0, width, height);
    ctx.fillStyle = 'rgba(15, 23, 42, 0.55)';
    ctx.fillRect(0, 0, width, height);
    const frameWidth = 28;
    for (let x = 0; x < width; x += frameWidth) {
      ctx.fillStyle = 'rgba(148, 163, 184, 0.25)';
      ctx.fillRect(x + 1, 8, frameWidth - 2, height - 16);
      ctx.strokeStyle = 'rgba(30, 41, 59, 0.6)';
      ctx.strokeRect(x + 1, 8, frameWidth - 2, height - 16);
    }
  }

  function stopFilmstrip() {
    window.clearTimeout(timelinePreviewState.renderTimerId);
    timelinePreviewState.cleanup?.();
    timelinePreviewState.dirty = true;
  }

  function queueFilmstripRender(force) {
    if (videoEditModal.hidden) return;
    const canvas = videoTimelineCanvas;
    const width = videoTimelineStrip.clientWidth;
    const height = videoTimelineStrip.clientHeight;
    if (!width || !height) return;
    const range = getTimelineWindow();
    const src = videoEditPreview.src;
    const token = `${src}|${width}x${height}|${range.start}|${range.end}`;
    if (!force && !timelinePreviewState.dirty && timelinePreviewState.sourceToken === token) return;
    stopFilmstrip();
    drawFilmstripPlaceholder();
    if (!state.duration || !src) return;
    timelinePreviewState.dirty = false;
    timelinePreviewState.sourceToken = token;
    timelinePreviewState.renderTimerId = window.setTimeout(() => {
      const ctx = canvas.getContext('2d');
      const video = document.createElement('video');
      const count = clamp(Math.ceil(width / 60), 5, 18);
      const step = width / count;
      let index = 0;
      const timeout = window.setTimeout(cleanup, 20000);
      function cleanup() {
        window.clearTimeout(timeout);
        video.onerror = video.onloadedmetadata = video.onseeked = null;
        video.removeAttribute('src');
        video.load();
        timelinePreviewState.cleanup = null;
      }
      function seek() {
        video.currentTime = Math.min(video.duration - 0.001, range.start + (index + 0.5) * range.duration / count);
      }
      timelinePreviewState.cleanup = cleanup;
      video.muted = true;
      video.playsInline = true;
      video.onerror = cleanup;
      video.onloadedmetadata = seek;
      video.onseeked = () => {
        const scale = Math.max(step / video.videoWidth, height / video.videoHeight);
        const w = step / scale;
        const h = height / scale;
        ctx.drawImage(video, (video.videoWidth - w) / 2, (video.videoHeight - h) / 2, w, h,
          index * step, 0, step - 1, height);
        if (++index === count) cleanup();
        else seek();
      };
      video.src = src;
    }, force ? 0 : 140);
  }

  function renderPlayhead() {
    const current = pendingSeek?.time ?? (videoEditPreview.currentTime || 0);
    const windowSec = getTimelineWindow();
    videoTimelinePlayhead.hidden = !state.duration || current < windowSec.start || current > windowSec.end;
    videoTimelinePlayhead.style.left = `${timelineTimeToX(current, videoTimelineSegments.clientWidth)}px`;
    const part = montage?.parts[montage.index];
    const elapsed = part ? part.at + (clamp(current, part.start, part.end) - part.start) / part.speed : current;
    videoCurrentTime.textContent = formatTime(elapsed);
    videoDuration.textContent = formatTime(montage ? montage.duration : state.duration);
    if (montage && scrubResume == null) videoMontageScrub.value = String(elapsed);
    renderSegmentControls();
  }

  let playbackFrame = 0;
  let playIntent = 0;
  let startingPlayback = null;
  const wantsPlayback = () => pendingSeek?.play ?? (startingPlayback === playIntent || !videoEditPreview.paused);
  let audioPreview = null;

  // Browsers without AudioTrackList play a separate copy of the selected AAC stream.
  function setPreviewAudio() {
    const clip = displayClip();
    const track = clip?.audioTrack ?? 0;
    const muted = !!clip && (state.muteAudio || state.outputMode === 'vidcov' || track < 0);
    const tracks = videoEditPreview.audioTracks;
    const hasTracks = tracks && tracks.length > track;
    const external = !muted && !hasTracks && track > 0;
    videoEditPreview.muted = muted || external;
    if (hasTracks && !muted) {
      for (let i = 0; i < tracks.length; i++) tracks[i].enabled = i === track;
    }
    const key = external ? `${state.item.storedName}/${track}` : '';
    if (key === (audioPreview?.key || '')) return;
    if (audioPreview) {
      audioPreview.controller.abort();
      audioPreview.media.pause();
      URL.revokeObjectURL(audioPreview.media.src);
      audioPreview = null;
    }
    if (!key) return;
    const current = audioPreview = { key, controller: new AbortController(), media: new Audio() };
    current.ready = fetch(toAbsoluteUrl(`video/audio/${key}`), { signal: current.controller.signal })
      .then(async response => {
        if (!response.ok) throw new Error();
        const blob = await response.blob();
        if (audioPreview === current) current.media.src = URL.createObjectURL(blob);
      })
      .catch(() => {
        if (audioPreview === current) setStatus(vt('Не удалось прослушать дорожку'), 0);
      });
  }

  function syncAudio() {
    const media = audioPreview?.media;
    if (!media?.src || videoEditPreview.paused || videoEditPreview.seeking) return;
    if (Math.abs(media.currentTime - videoEditPreview.currentTime) > 0.1) media.currentTime = videoEditPreview.currentTime;
    media.playbackRate = videoEditPreview.playbackRate;
    if (media.paused && !media.ended) media.play().catch(() => setStatus(vt('Не удалось прослушать дорожку'), 0));
  }

  async function playPreview() {
    const intent = ++playIntent;
    startingPlayback = intent;
    videoPlayToggle.textContent = '⏸';
    if (audioPreview) await audioPreview.ready;
    if (intent !== playIntent || videoEditModal.hidden) return;
    try {
      await videoEditPreview.play();
    } catch (error) {
      if (error.name !== 'AbortError' && intent === playIntent) setStatus(vt('Не удалось воспроизвести видео'), 0);
    } finally {
      if (intent === playIntent) {
        startingPlayback = null;
        videoPlayToggle.textContent = videoEditPreview.paused ? '▶' : '⏸';
      }
    }
  }

  function startMontage(fromBeginning) {
    if (!clips.size) return;
    revealPreview();
    const parts = [];
    let duration = 0;
    for (const [name, clip] of clips) {
      for (const [index, segment] of clip.segments.entries()) {
        parts.push({ ...segment, name, index, at: duration, speed: clip.speed });
        duration += (segment.end - segment.start) / clip.speed;
      }
    }
    const time = videoEditPreview.currentTime;
    let index = fromBeginning ? 0 : parts.findIndex(p => p.name === state.item?.storedName && time < p.end);
    if (index < 0) index = 0;
    montage = { parts, index, duration };
    videoMontageScrub.max = String(duration);
    const part = parts[index];
    const start = !fromBeginning && part.name === state.item?.storedName && time < part.end ? Math.max(time, part.start) : part.start;
    playPart(index, start, true);
  }

  function playPart(index, time, play) {
    const part = montage.parts[index];
    const changed = index !== montage.index;
    montage.index = index;
    if (state.item?.storedName !== part.name) {
      selectPreview(findOriginalByStoredName(part.name), 'montage', time, play);
      return;
    }
    if (pendingSeek) {
      state.view = 'montage';
      pendingSeek = { time, play };
      renderPlayhead();
      return;
    }
    const entering = state.view !== 'montage';
    state.view = 'montage';
    if (entering) {
      renderAll();
      selectLibraryRow();
    } else if (changed) renderTimeline();
    if (Math.abs(videoEditPreview.currentTime - time) > 0.001) videoEditPreview.currentTime = time;
    renderPlayhead();
    if (play && videoEditPreview.paused) playPreview();
  }

  function exitMontage() {
    if (!montage) return;
    playIntent++;
    videoPlayToggle.textContent = '▶';
    montage = null;
    scrubResume = null;
    videoEditPreview.pause();
    state.view = 'clip';
    renderAll();
    selectLibraryRow();
  }

  function advancePlayback() {
    if (!montage || !state.duration || videoEditPreview.seeking || scrubResume != null) return;
    const { parts, index } = montage;
    const part = parts[index];
    if (!videoEditPreview.ended && (videoEditPreview.paused || videoEditPreview.currentTime < part.end)) return;
    const next = parts[index + 1];
    if (!next) {
      exitMontage();
      videoEditPreview.currentTime = Math.max(part.start, part.end - 0.04);
      return;
    }
    const continuous = part.name === next.name && part.end === next.start;
    if (continuous) {
      montage.index++;
      renderTimeline();
    }
    else playPart(index + 1, next.start, true);
  }

  function tick() {
    window.cancelAnimationFrame(playbackFrame);
    advancePlayback();
    renderPlayhead();
    if (!videoEditPreview.paused) playbackFrame = window.requestAnimationFrame(tick);
  }

  function renderOutputControls() {
    const vidcov = state.outputMode === 'vidcov';
    const locked = !isEditing() || busy();
    const muted = vidcov || state.muteAudio;
    videoMuteAudio.checked = muted;
    videoMuteAudio.disabled = locked || vidcov;
    videoMuteLabel.textContent = vt('Без звука');
    videoMuteLabel.parentElement.classList.toggle('is-active', muted);
    videoMuteLabel.parentElement.classList.toggle('is-locked', locked || vidcov);
    videoModeVidcov.disabled = locked;
    videoModeVidcov.classList.toggle('is-active', vidcov);
    videoModeVidcov.setAttribute('aria-pressed', String(vidcov));
    for (const btn of sizeLimitButtons) {
      const active = !vidcov && parseFloat(btn.dataset.sizeLimit) === state.targetSizeMb;
      btn.classList.toggle('is-active', active);
      btn.setAttribute('aria-pressed', String(active));
      btn.disabled = locked;
    }
    const clip = displayClip();
    const count = state.item?.audioTrackCount ?? 1;
    videoAudioTrack.hidden = !clip || count === 0;
    videoAudioTrack.disabled = locked || muted;
    if (clip && count) {
      const options = [new Option(vt('Клип без звука'), '-1')];
      for (let i = 0; i < count; i++) options.push(new Option(`${vt('Дорожка')} ${i + 1}`, String(i)));
      videoAudioTrack.replaceChildren(...options);
      videoAudioTrack.value = String(clip.audioTrack);
    }
    setPreviewAudio();
    videoUploadBtn.disabled = videoEmptyUpload.disabled = busy();
    videoCancelJob.hidden = !pendingJob;
    schedulePlan();
    renderSaveButton();
  }

  function renderAll() {
    renderOverlayTemplates();
    renderPlaybackState();
    renderTimeline();
    renderTimelineClipControls();
    renderOutputControls();
    if (!busy()) showPlan(exportPlan);
  }

  function closeTimelineAddMenu() {
    videoTimelineAddMenu.hidden = true;
    videoTimelineAddBtn.setAttribute('aria-expanded', 'false');
    clearList(videoTimelineAddMenu);
  }

  function positionTimelineAddMenu() {
    if (!videoTimelineAddMenu || !videoTimelineAddBtn || videoTimelineAddMenu.hidden) return;
    const btnRect = videoTimelineAddBtn.getBoundingClientRect();
    const vw = document.documentElement ? document.documentElement.clientWidth : window.innerWidth;
    const vh = document.documentElement ? document.documentElement.clientHeight : window.innerHeight;
    const menuWidth = videoTimelineAddMenu.offsetWidth;
    const margin = 10;
    let left = btnRect.right - menuWidth;
    left = clamp(left, margin, Math.max(margin, vw - menuWidth - margin));
    const topBelow = btnRect.bottom + 8;
    const menuHeight = videoTimelineAddMenu.offsetHeight;
    const preferred = topBelow + menuHeight <= vh - margin ? topBelow : btnRect.top - menuHeight - 8;
    const top = clamp(preferred, margin, Math.max(margin, vh - menuHeight - margin));
    videoTimelineAddMenu.style.left = `${Math.round(left)}px`;
    videoTimelineAddMenu.style.top = `${Math.round(top)}px`;
  }

  function openTimelineAddMenu() {
    if (!videoTimelineAddMenu) return;
    renderTimelineAddMenu();
    videoTimelineAddMenu.hidden = false;
    videoTimelineAddBtn.setAttribute('aria-expanded', 'true');
    positionTimelineAddMenu();
    videoTimelineAddMenu.querySelector('button:enabled')?.focus({ preventScroll: true });
  }

  function selectLibraryRow() {
    for (const row of videoEditModal.querySelectorAll('.video-list-item')) {
      row.classList.toggle('is-active', row.dataset.name === state.item?.storedName);
    }
    for (const node of videoTimelineClips.children) {
      node.classList.toggle('is-active', !!displayClip() && node.dataset.name === state.item?.storedName);
    }
  }

  function revealPreview() {
    videoPreviewStage.parentElement.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }

  function selectPreview(item, view, time = null, play = false) {
    if (view !== 'montage') {
      montage = null;
      scrubResume = null;
    }
    const version = ++previewVersion;
    playIntent++;
    videoEditPreview.pause();
    state.item = item ?? null;
    state.view = item ? view : 'empty';
    const selected = displayClip();
    pendingSeek = item ? { time: time ?? selected?.segments[selected.active].start ?? 0, play } : null;
    videoPlayToggle.textContent = play ? '⏸' : '▶';
    state.duration = 0;
    state.timelineStartSec = 0;
    state.timelineZoom = 1;
    timelineDrag = null;
    stopFilmstrip();
    videoEditPreview.onloadedmetadata = () => {
      if (version !== previewVersion || !item) return;
      state.duration = item.durationSeconds || videoEditPreview.duration;
      const clip = displayClip();
      if (clip && !clipDuration(clip)) clip.segments = [{ start: 0, end: state.duration }];
      const target = pendingSeek;
      pendingSeek = null;
      videoEditPreview.onloadedmetadata = null;
      videoEditPreview.currentTime = clamp(target.time, 0, state.duration);
      renderAll();
      if (target.play && montage) playPreview();
    };
    if (item) videoEditPreview.src = toAbsoluteUrl(item.relativePath);
    else {
      videoEditPreview.removeAttribute('src');
      videoEditPreview.load();
    }
    renderAll();
    selectLibraryRow();
    if (item && view !== 'montage') revealPreview();
  }

  function viewItem(item) {
    if (item.kind === 'processed') return selectPreview(item, 'result');
    if (!clips.size) return addTimelineClip(item.storedName);
    const included = clips.has(item.storedName);
    selectPreview(item, included ? 'clip' : 'library');
    if (!busy()) setStatus(vt(included ? 'Правки применяются к выбранному клипу' : 'Только просмотр. Состав монтажа не изменился.'), 0);
  }

  function returnToEdit() {
    if (montage) {
      displayClip().active = montage.parts[montage.index].index;
      exitMontage();
      revealPreview();
      return;
    }
    const name = clips.has(state.item?.storedName) ? state.item.storedName : clips.keys().next().value;
    selectPreview(findOriginalByStoredName(name), 'clip', state.view === 'source' ? videoEditPreview.currentTime : null);
  }

  function addTimelineClip(name) {
    const item = findOriginalByStoredName(name);
    if (!item || clips.has(name) || busy()) return;
    clips.set(name, createClip(item.durationSeconds));
    closeTimelineAddMenu();
    selectPreview(item, 'clip');
    setStatus(vt('Клип добавлен в монтаж'), 0);
  }

  function removeTimelineClip(name) {
    if (busy() || montage) return;
    const index = Array.from(clips.keys()).indexOf(name);
    if (!clips.delete(name)) return;
    if (state.item?.storedName === name) {
      const next = Array.from(clips.keys())[Math.min(index, clips.size - 1)];
      selectPreview(findOriginalByStoredName(next), 'clip');
    } else renderAll();
  }

  function updateClipLabels() {
    for (const node of videoTimelineClips.children) {
      const clip = clips.get(node.dataset.name);
      if (clip) node.querySelector('.timeline-clip-duration').textContent = formatTime(clipDuration(clip));
    }
  }

  // Decode each visible thumbnail once. Reuse it in the library, the timeline and the picker.
  const thumbnails = new Map();
  const thumbObserver = new IntersectionObserver(entries => {
    for (const { target, isIntersecting } of entries) {
      if (!isIntersecting) continue;
      thumbObserver.unobserve(target);
      const path = target.dataset.path;
      if (!thumbnails.has(path)) thumbnails.set(path, loadThumbnail(path));
      thumbnails.get(path).then(url => {
        if (url && target.isConnected) target.src = url;
      });
    }
  });

  function loadThumbnail(path) {
    return new Promise(resolve => {
      const video = document.createElement('video');
      video.muted = true;
      video.playsInline = true;
      const done = url => {
        window.clearTimeout(timeout);
        video.onerror = video.onloadedmetadata = video.onseeked = null;
        video.removeAttribute('src');
        video.load();
        resolve(url);
      };
      const timeout = window.setTimeout(() => done(null), 12000);
      video.onerror = () => done(null);
      video.onloadedmetadata = () => { video.currentTime = Math.min(0.2, video.duration / 2); };
      video.onseeked = () => {
        const canvas = document.createElement('canvas');
        canvas.width = 144;
        canvas.height = 84;
        const scale = Math.max(canvas.width / video.videoWidth, canvas.height / video.videoHeight);
        const w = video.videoWidth * scale;
        const h = video.videoHeight * scale;
        canvas.getContext('2d').drawImage(video, (canvas.width - w) / 2, (canvas.height - h) / 2, w, h);
        done(canvas.toDataURL('image/jpeg', 0.8));
      };
      video.src = toAbsoluteUrl(path);
    });
  }

  function thumbnail(item) {
    const img = document.createElement('img');
    img.alt = '';
    img.className = 'video-thumb-media';
    img.dataset.path = item.relativePath;
    thumbObserver.observe(img);
    return img;
  }

  function clearList(list) {
    list.querySelectorAll('[data-path]').forEach(img => thumbObserver.unobserve(img));
    list.replaceChildren();
  }

  function renderTimelineAddMenu() {
    clearList(videoTimelineAddMenu);
    if (!originals.length) videoTimelineAddMenu.textContent = vt('Сначала загрузите видео');
    for (const item of originals) {
      const option = document.createElement('button');
      option.type = 'button';
      option.className = 'timeline-add-item';
      option.disabled = clips.has(item.storedName);
      option.classList.toggle('is-used', option.disabled);
      const thumb = document.createElement('div');
      thumb.className = 'timeline-add-item-thumb';
      thumb.appendChild(thumbnail(item));
      const info = document.createElement('span');
      info.textContent = `${item.originalName} · ${formatTime(item.durationSeconds)}`;
      option.append(thumb, info);
      option.addEventListener('click', () => addTimelineClip(item.storedName));
      videoTimelineAddMenu.appendChild(option);
    }
  }

  function renderTimelineClipControls() {
    const existing = Array.from(videoTimelineClips.children);
    if (existing.length !== clips.size || existing.some((node, i) => node.dataset.name !== Array.from(clips.keys())[i])) {
      clearList(videoTimelineClips);
      for (const name of clips.keys()) {
        const item = findOriginalByStoredName(name);
        if (!item) continue;
        const node = document.createElement('div');
        node.className = 'timeline-clip-item';
        node.dataset.name = name;
        const open = document.createElement('button');
        open.type = 'button';
        open.className = 'timeline-clip-open';
        open.title = item.originalName;
        open.setAttribute('aria-label', item.originalName);
        const duration = document.createElement('span');
        duration.className = 'timeline-clip-duration';
        open.append(thumbnail(item), duration);
        open.onclick = () => {
          if (state.view !== 'clip' || state.item?.storedName !== name) viewItem(item);
        };
        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'timeline-clip-remove';
        remove.setAttribute('aria-label', `${vt('Убрать из монтажа')} ${item.originalName}`);
        remove.textContent = '×';
        remove.onclick = () => removeTimelineClip(name);
        node.append(open, remove);
        videoTimelineClips.appendChild(node);
      }
    }
    for (const remove of videoTimelineClips.querySelectorAll('.timeline-clip-remove')) remove.disabled = !!montage || busy();
    updateClipLabels();
    selectLibraryRow();
  }

  async function deleteItem(item, button) {
    if (!window.confirm(`${vt('Удалить видео безвозвратно?')} ${item.originalName}`)) return;
    button.disabled = true;
    const row = button.closest('.video-list-item');
    row.querySelector('[role=alert]')?.remove();
    const reportError = code => {
      const notice = document.createElement('span');
      notice.setAttribute('role', 'alert');
      notice.textContent = vt(code);
      row.appendChild(notice);
      if (!busy()) setStatus(notice.textContent, 0);
    };
    try {
      const response = await fetch(toAbsoluteUrl('delete-video'), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ storedName: item.storedName })
      });
      const result = await response.json().catch(() => null);
      if (!response.ok || !result?.ok) {
        reportError(result?.code || 'video_delete_failed');
        return;
      }
      if (montage && clips.has(item.storedName)) exitMontage();
      if (item.kind !== 'processed') clips.delete(item.storedName);
      if (state.item?.relativePath === item.relativePath) selectPreview(null, 'empty');
      thumbnails.delete(item.relativePath);
      await loadVideoHistory();
      if (!busy()) setStatus(vt('Видео удалено'), 0);
    } catch {
      reportError('video_delete_failed');
    } finally { button.disabled = false; }
  }

  function renderVideoLists() {
    for (const [items, list] of [[originals, videoOriginalsList], [processed, videoProcessedList]]) {
      clearList(list);
      if (!items.length) list.textContent = vt(list === videoOriginalsList ? 'Загрузок пока нет' : 'Результатов пока нет');
      for (const item of items) {
        const row = document.createElement('div');
        row.dataset.name = item.storedName;
        row.className = 'video-list-item';
        row.classList.toggle('is-processed', item.kind === 'processed');
        const thumb = document.createElement('div');
        thumb.className = 'video-thumb';
        thumb.appendChild(thumbnail(item));
        const meta = document.createElement('button');
        meta.type = 'button';
        meta.className = 'video-list-meta';
        const title = document.createElement('strong');
        title.textContent = meta.title = item.originalName || item.storedName;
        const details = document.createElement('span');
        details.textContent = `${formatTime(item.durationSeconds)} · ${formatSizeMb(item.size)}`;
        meta.append(title, details);
        const actions = document.createElement('div');
        actions.className = 'video-list-actions';
        const link = document.createElement('a');
        link.className = 'btn small';
        link.textContent = '↓';
        link.title = link.ariaLabel = vt('Скачать MP4');
        link.href = toAbsoluteUrl(item.relativePath);
        link.download = `${title.textContent.replace(/\.[^.]+$/, '')}.mp4`;
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'btn small';
        button.title = button.ariaLabel = vt('Удалить видео');
        button.textContent = '×';
        button.onclick = () => deleteItem(item, button);
        actions.append(link, button);
        row.onclick = event => {
          if (!actions.contains(event.target)) viewItem(item);
        };
        row.append(thumb, meta, actions);
        list.appendChild(row);
      }
    }
    selectLibraryRow();
  }

  async function loadVideoHistory() {
    if (videoEditModal.hidden) return;
    const { signal } = modalPollingController;
    const version = ++historyVersion;
    try {
      const response = await fetch(toAbsoluteUrl('video-history'), { cache: 'no-store', signal });
      if (!response.ok) throw new Error();
      const items = await response.json();
      if (signal.aborted || version !== historyVersion) return;
      originals = items.filter(item => item.kind !== 'processed');
      processed = items.filter(item => item.kind === 'processed');
      const available = new Set(items.map(item => item.relativePath));
      for (const path of thumbnails.keys()) if (!available.has(path)) thumbnails.delete(path);
      for (const name of clips.keys()) {
        if (findOriginalByStoredName(name)) continue;
        if (montage) exitMontage();
        clips.delete(name);
      }
      if (state.item && !available.has(state.item.relativePath)) selectPreview(null, 'empty');
      renderVideoLists();
      renderAll();
      return true;
    } catch {
      if (!signal.aborted && version === historyVersion) setStatus(vt('loadError'), 0);
      return false;
    }
  }

  function readPendingJob() {
    try {
      const job = JSON.parse(sessionStorage.getItem(jobKey));
      if (['jobs', 'upload-jobs'].includes(job?.kind) && /^[0-9a-f-]{36}$/i.test(job.id)) return job;
    } catch { /* Session storage may be disabled. */ }
    return null;
  }

  function rememberJob(job) {
    pendingJob = job;
    try {
      if (job) sessionStorage.setItem(jobKey, JSON.stringify(job));
      else sessionStorage.removeItem(jobKey);
    } catch { /* The in-memory job still survives closing the dialog. */ }
  }

  function jobUrl(job) {
    return toAbsoluteUrl(`video/${job.kind}/${job.id}`);
  }

  async function pollJob(job) {
    const { signal } = modalPollingController;
    const upload = job.kind === 'upload-jobs';
    let retries = 0;
    while (!signal.aborted && job === pendingJob) {
      let data;
      try {
        const response = await fetch(jobUrl(job), { cache: 'no-store', signal });
        if (response.status === 404) data = { status: 'EXPIRED' };
        else {
          if (!response.ok) throw new Error();
          data = await response.json();
        }
        retries = 0;
      } catch {
        if (signal.aborted) return;
        setStatus(vt('Связь прервалась. Повторяем запрос…'), null, { indeterminate: true });
        await waitForPollDelay(Math.min(15000, 1000 * 2 ** ++retries), signal).catch(() => {});
        continue;
      }
      if (signal.aborted || job !== pendingJob) return;
      const status = normalizeJobStatus(data.status);
      if (data.plan) showPlan(data.plan);
      if (status === 'RUNNING' || status === 'QUEUED') {
        const pct = parseProgressPercent(data.progress);
        const waiting = status === 'QUEUED';
        const label = waiting ? vt('В очереди') : vt(upload ? 'videoNormalize' : 'videoProcessing');
        const elapsed = (Date.now() - job.start) / 1000;
        const eta = pct > 1 && pct < 100 ? ` · ≈ ${formatEta(elapsed * (100 - pct) / pct)} ${vt('etaLeft')}` : '';
        setStatus(waiting || pct === null ? label : `${label} ${Math.floor(pct)}%${eta}`, pct, { indeterminate: waiting || !pct });
        await waitForPollDelay(1000, signal).catch(() => {});
        continue;
      }

      rememberJob(null);
      if (status === 'SUCCEEDED') {
        const loaded = await loadVideoHistory();
        if (signal.aborted) return;
        if (loaded && (previewVersion === job.version || !state.item)) {
          const item = upload ? findOriginalByStoredName(data.storedName) :
            processed.find(entry => entry.relativePath === data.relativeOutputPath);
          if (item) viewItem(item);
        }
        setStatus(vt(!loaded ? 'Готово. Обновите список файлов.' : upload
          ? state.view === 'library' ? 'Загружено в библиотеку. Монтаж не изменился.' : 'Видео загружено'
          : 'Готово. Видео в списке результатов.'), 100);
      } else {
        const error = status === 'CANCELED' ? 'Задача отменена' : status === 'EXPIRED' ? 'Срок задания истёк' :
          data.error || (upload ? 'video_normalization_failed' : 'video_processing_failed');
        setStatus(vt(error), 0);
        if (status === 'EXPIRED') await loadVideoHistory();
      }
      renderAll();
      break;
    }
  }

  async function submitJob(file) {
    if (busy() || videoEditModal.hidden || (!file && videoEditSave.disabled)) return;
    if (montage) exitMontage();
    const version = previewVersion;
    sending = true;
    renderAll();
    setStatus(vt(file ? 'videoUploading' : 'videoProcessing'), 0);
    try {
      let data;
      if (file) {
        const form = new FormData();
        form.append('file', file);
        const response = await uploadFormWithProgress('upload-video', form, pct =>
          setStatus(`${vt('videoUploading')} ${Math.round(pct)}%`, pct));
        if (!response.ok) throw new Error(vt(response.status === 413 ? 'Файл слишком большой' :
          response.status === 429 ? 'Слишком много запросов. Повторите позже.' : 'videoUploadErrorPrefix'));
        data = response.data;
      } else {
        const response = await fetch(toAbsoluteUrl('video-process'), {
          method: 'POST', headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(buildRequest())
        });
        data = await response.json().catch(() => null);
        if (data?.plan) showPlan(data.plan);
        if (!response.ok) throw new Error(vt(data?.code || (response.status === 429 ?
          'Слишком много запросов. Повторите позже.' : 'video_processing_failed')));
      }
      if (!data?.jobId) throw new Error(vt('Не получен номер задания'));
      // Closing while the POST is in flight must not orphan the accepted job.
      rememberJob({ id: data.jobId, kind: file ? 'upload-jobs' : 'jobs', version, start: Date.now() });
      setStatus(vt('В очереди'), null, { indeterminate: true });
      if (!videoEditModal.hidden) pollJob(pendingJob);
    } catch (error) {
      setStatus(error.message || vt('loadError'), 0);
    } finally {
      sending = false;
      renderAll();
    }
  }

  videoCancelJob.onclick = async () => {
    const job = pendingJob;
    if (!job) return;
    videoCancelJob.disabled = true;
    try {
      const response = await fetch(`${jobUrl(job)}/cancel`, { method: 'POST' });
      if (!response.ok && response.status !== 404) throw new Error();
      if (pendingJob === job) setStatus(vt('Проверяем статус задания…'), 0);
    } catch {
      setStatus(vt('Не удалось отменить задачу. Повторите попытку.'), 0);
    } finally { videoCancelJob.disabled = false; }
  };

  function openModal() {
    if (!videoEditModal.hidden) return;
    modalPollingController = new AbortController();
    videoEditModal.hidden = false;
    setStatus(vt(pendingJob ? 'Проверяем статус задания…' : sending ? 'Отправка…' : 'Готово'), 0);
    closeTimelineAddMenu();
    renderAll();
    loadVideoHistory();
    loadOverlayTemplates();
    if (pendingJob) pollJob(pendingJob);
  }

  function closeModal() {
    if (videoEditModal.hidden) return;
    playIntent++;
    videoEditModal.hidden = true;
    modalPollingController?.abort();
    window.clearTimeout(planTimer);
    planController?.abort();
    planController = null;
    planKey = '';
    if (montage) exitMontage();
    stopFilmstrip();
    closeTimelineAddMenu();
    videoEditPreview.pause();
  }

  videoEditToolBtn.onclick = openModal;
  videoEditCloseBtn.onclick = closeModal;
  videoEditModal.addEventListener('click', event => { if (event.target.dataset.close) closeModal(); });
  for (const btn of toolButtons) btn.onclick = () => {
    state.tool = btn.dataset.tool;
    renderToolState();
    revealPreview();
  };
  videoSplitSegment.onclick = () => editSegments('split');
  videoAddSegment.onclick = () => editSegments('add');
  videoRemoveSegment.onclick = () => editSegments('remove');
  videoResetBtn.onclick = () => resetEdits(true);
  videoResetClip.onclick = () => resetEdits(false);
  videoShowSource.onclick = () => selectPreview(state.item, 'source', videoEditPreview.currentTime);
  videoReturnToEdit.onclick = returnToEdit;
  videoAddPreview.onclick = () => addTimelineClip(state.item.storedName);
  videoPlayMontage.onclick = () => startMontage(true);
  videoPlayToggle.onclick = () => {
    if (wantsPlayback()) {
      playIntent++;
      videoEditPreview.pause();
      videoPlayToggle.textContent = '▶';
    }
    else if (isEditing()) startMontage(false);
    else playPreview();
  };
  function scrubMontage(commit) {
    if (!montage) return;
    if (scrubResume == null) scrubResume = wantsPlayback();
    playIntent++;
    videoEditPreview.pause();
    const position = videoMontageScrub.valueAsNumber;
    const index = montage.parts.findLastIndex(part => position >= part.at);
    const part = montage.parts[index];
    const play = commit && scrubResume;
    if (commit) scrubResume = null;
    playPart(index, clamp(part.start + (position - part.at) * part.speed, part.start, part.end), play);
  }
  videoMontageScrub.oninput = () => scrubMontage(false);
  videoMontageScrub.onchange = () => scrubMontage(true);
  videoMontageScrub.onpointercancel = () => scrubMontage(true);
  videoEditPreview.addEventListener('play', () => {
    videoPlayToggle.textContent = '⏸';
    tick();
  });
  videoEditPreview.addEventListener('pause', () => {
    videoPlayToggle.textContent = '▶';
    audioPreview?.media.pause();
    window.cancelAnimationFrame(playbackFrame);
  });
  videoEditPreview.addEventListener('timeupdate', () => {
    advancePlayback();
    renderPlayhead();
    syncAudio();
  });
  videoEditPreview.addEventListener('ended', advancePlayback);
  videoEditPreview.addEventListener('playing', syncAudio);
  videoEditPreview.addEventListener('seeked', syncAudio);
  for (const type of ['waiting', 'seeking']) videoEditPreview.addEventListener(type, () => audioPreview?.media.pause());
  videoEditPreview.addEventListener('error', () => {
    if (!state.item || videoEditModal.hidden) return;
    exitMontage();
    setStatus(vt('Не удалось воспроизвести видео'), 0);
  });

  videoPreviewStage.addEventListener('pointerdown', dragFrame);
  videoCropZoom.oninput = () => changeClip(clip => { clip[state.outputMode].zoom = videoCropZoom.valueAsNumber; });
  byId('videoFrameReset').onclick = () => changeClip(clip => { clip[state.outputMode] = defaultFrame(); });
  for (const btn of cropRatioButtons) btn.onclick = () => changeClip(() => {
    const [w, h] = btn.dataset.cropRatio.split(':').map(Number);
    state.aspect = w / h;
  });
  videoRotateCw.onclick = () => changeClip(clip => { clip.rotateDeg = (clip.rotateDeg + 90) % 360; });
  videoRotateCcw.onclick = () => changeClip(clip => { clip.rotateDeg = (clip.rotateDeg + 270) % 360; });
  videoRotateReset.onclick = () => changeClip(clip => { clip.rotateDeg = 0; });
  videoSpeedRange.oninput = () => changeClip(clip => { clip.speed = videoSpeedRange.valueAsNumber; });
  videoFlipH.onclick = () => changeClip(clip => { clip.flipH = !clip.flipH; });
  videoFlipV.onclick = () => changeClip(clip => { clip.flipV = !clip.flipV; });
  videoFlipReset.onclick = () => changeClip(clip => { clip.flipH = clip.flipV = false; });
  videoAudioTrack.onchange = () => changeClip(clip => { clip.audioTrack = Number(videoAudioTrack.value); });
  videoMuteAudio.onchange = () => changeClip(() => { state.muteAudio = videoMuteAudio.checked; });
  videoModeVidcov.onclick = () => changeClip(() => {
    state.outputMode = state.outputMode === 'vidcov' ? 'episod' : 'vidcov';
  });
  for (const btn of sizeLimitButtons) btn.onclick = () => changeClip(() => {
    state.outputMode = 'episod';
    state.targetSizeMb = parseFloat(btn.dataset.sizeLimit);
  });

  videoTimelineAddBtn.onclick = () => {
    if (videoTimelineAddMenu.hidden) openTimelineAddMenu();
    else closeTimelineAddMenu();
  };
  document.addEventListener('pointerdown', event => {
    if (!videoTimelineAddMenu.hidden && !videoTimelineAddMenu.contains(event.target) &&
        !videoTimelineAddBtn.contains(event.target)) closeTimelineAddMenu();
  });
  window.addEventListener('resize', positionTimelineAddMenu);
  videoEditModal.addEventListener('scroll', positionTimelineAddMenu, true);
  new ResizeObserver(() => {
    if (videoEditModal.hidden) return;
    renderPlaybackState();
    renderTimeline();
  }).observe(videoPreviewStage.parentElement);
  window.addEventListener('keydown', event => {
    if (videoEditModal.hidden) return;
    if (event.key === 'Escape' && !videoTimelineAddMenu.hidden) {
      event.preventDefault();
      event.stopPropagation();
      closeTimelineAddMenu();
      videoTimelineAddBtn.focus();
      return;
    }
    if (!isEditing() || busy() || timelineDrag || !event.altKey ||
      !['ArrowLeft', 'ArrowRight'].includes(event.key)) return;
    const clip = displayClip();
    const step = (event.key === 'ArrowLeft' ? -1 : 1) * (event.ctrlKey ? 1 : 0.1);
    const edge = event.shiftKey ? 'end' : 'start';
    clip.segments[clip.active] = adjustSegment(clip.segments, clip.active, edge, step, state.duration);
    videoEditPreview.currentTime = clip.segments[clip.active][edge];
    finishSegmentEdit();
    event.preventDefault();
  }, true);

  videoUploadBtn.onclick = videoEmptyUpload.onclick = () => videoUploadInput.click();
  videoUploadInput.onchange = () => {
    const file = videoUploadInput.files[0];
    videoUploadInput.value = '';
    if (file) submitJob(file);
  };
  videoEditSave.onclick = () => submitJob(null);
  videoHistoryRefresh.onclick = videoProcessedRefresh.onclick = loadVideoHistory;
  window.addEventListener('jmaka:language-changed', () => {
    renderAll();
    showPlan(exportPlan);
    renderVideoLists();
  });

  if (videoTimelineStrip) {
    videoTimelineStrip.addEventListener('pointerdown', handleTimelinePointerDown);
    videoTimelineStrip.addEventListener('wheel', handleTimelineWheel, { passive: false });
  }
  if (videoTimelineZoomIn) videoTimelineZoomIn.addEventListener('click', () => {
    setTimelineZoom((state.timelineZoom || 1) * 1.25);
    renderTimeline();
  });
  if (videoTimelineZoomOut) videoTimelineZoomOut.addEventListener('click', () => {
    setTimelineZoom((state.timelineZoom || 1) / 1.25);
    renderTimeline();
  });
  if (videoTimelineZoomFit) videoTimelineZoomFit.addEventListener('click', () => {
    state.timelineZoom = 1;
    state.timelineStartSec = 0;
    renderTimeline();
  });
  if (videoTimelineOverview) {
    videoTimelineOverview.addEventListener('pointerdown', (event) => {
      if (!state.duration || !event.isPrimary || event.button !== 0) return;
      if (event.target === videoTimelineOverviewWindow) {
        timelineOverviewDrag = {
          startX: event.clientX,
          startSec: state.timelineStartSec
        };
        videoTimelineOverviewWindow.classList.add('is-dragging');
      } else {
        setOverviewCenterByClientX(event.clientX);
      }
      const move = (moveEvent) => {
        if (!timelineOverviewDrag || !videoTimelineOverview) return;
        const rect = videoTimelineOverview.getBoundingClientRect();
        const dx = moveEvent.clientX - timelineOverviewDrag.startX;
        const secPerPx = rect.width > 0 ? (state.duration / rect.width) : 0;
        state.timelineStartSec = timelineOverviewDrag.startSec + dx * secPerPx;
        clampTimelineStart();
        renderTimeline();
      };
      const up = () => {
        timelineOverviewDrag = null;
        if (videoTimelineOverviewWindow) videoTimelineOverviewWindow.classList.remove('is-dragging');
      };
      trackPointer(event, move, up);
    });
  }

  if (videoOverlayUploadBtn && videoOverlayInput) {
    videoOverlayUploadBtn.addEventListener('click', () => videoOverlayInput.click());
  }

  if (videoOverlayInput) {
    videoOverlayInput.addEventListener('change', async () => {
      const file = videoOverlayInput.files && videoOverlayInput.files[0];
      if (!file || videoOverlayUploadBtn.disabled) return;
      uploadingTemplate = true;
      renderToolState();
      renderSaveButton();
      const form = new FormData();
      form.append('file', file);
      setStatus(vt('Загружаем шаблон…') + ' 0%', 0);
      try {
        const res = await uploadFormWithProgress('upload-video-overlay-template', form, (pct) => {
          setStatus(`${vt('Загружаем шаблон…')} ${Math.round(pct)}%`, pct);
        });
        const data = res.data;
        if (!res.ok) {
          setStatus(vt(data?.code || 'loadError', 'Overlay upload failed.'), 0);
          return;
        }
        state.overlayTemplateRelativePath = data && data.relativePath ? data.relativePath : null;
        await loadOverlayTemplates();
        setStatus(vt('Шаблон загружен'), 100);
      } catch (err) {
        setStatus(vt('Ошибка изменения шаблона'), 0);
      } finally {
        videoOverlayInput.value = '';
        uploadingTemplate = false;
        renderToolState();
        schedulePlan();
        renderSaveButton();
      }
    });
  }

  if (videoOverlaySelect) {
    videoOverlaySelect.addEventListener('change', () => {
      const value = videoOverlaySelect.value || null;
      state.overlayTemplateRelativePath = value;
      schedulePlan();
      renderOverlayPreview();
      if (videoOverlayRenameBtn) videoOverlayRenameBtn.disabled = !value;
      if (videoOverlayDeleteBtn) videoOverlayDeleteBtn.disabled = !value;
    });
  }

  if (videoOverlayRenameBtn) {
    videoOverlayRenameBtn.addEventListener('click', async () => {
      const selected = getSelectedOverlayTemplate();
      if (!selected || !selected.fileName) return;
      const currentName = selected.displayName || selected.fileName;
      const nextName = window.prompt(vt('Название шаблона'), currentName);
      if (nextName === null) return;
      const normalized = String(nextName || '').trim();
      if (!normalized) return;
      setStatus(vt('Переименовываем шаблон…'), null, { indeterminate: true });
      try {
        const res = await fetch(toAbsoluteUrl(`video-overlay-templates/${encodeURIComponent(selected.fileName)}/rename`), {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ displayName: normalized })
        });
        const data = await res.json().catch(() => null);
        if (!res.ok) {
          throw new Error(data && data.error ? data.error : `rename failed (${res.status})`);
        }
        await loadOverlayTemplates();
        state.overlayTemplateRelativePath = data && data.relativePath ? data.relativePath : state.overlayTemplateRelativePath;
        renderOverlayTemplates();
        renderOverlayPreview();
        setStatus(vt('Шаблон переименован'), 100);
      } catch (err) {
        setStatus(vt('Ошибка изменения шаблона'), 0);
      }
    });
  }

  if (videoOverlayDeleteBtn) {
    videoOverlayDeleteBtn.addEventListener('click', async () => {
      const selected = getSelectedOverlayTemplate();
      if (!selected || !selected.fileName) return;
      const name = selected.displayName || selected.fileName;
      if (!window.confirm(`${vt('Удалить шаблон?')} ${name}`)) return;

      setStatus(vt('Удаляем шаблон…'), null, { indeterminate: true });
      try {
        const res = await fetch(toAbsoluteUrl(`video-overlay-templates/${encodeURIComponent(selected.fileName)}`), {
          method: 'DELETE'
        });
        const data = await res.json().catch(() => null);
        if (!res.ok) {
          throw new Error(data && data.error ? data.error : `delete failed (${res.status})`);
        }
        if (state.overlayTemplateRelativePath === selected.relativePath) {
          state.overlayTemplateRelativePath = null;
        }
        await loadOverlayTemplates();
        renderOverlayTemplates();
        renderOverlayPreview();
        setStatus(vt('Шаблон удалён'), 100);
      } catch (err) {
        setStatus(vt('Ошибка изменения шаблона'), 0);
      }
    });
  }

  renderAll();
})();
