// ----- OknoScale geometry helpers -----

function placeOknoImage(state, element, win, image, factor = 1) {
  if (!image.w || !image.h || !win.w || !win.h) return;
  const cx = win.x + win.w / 2;
  const cy = win.y + win.h / 2;
  const scale = Math.max(factor, win.w / image.w, win.h / image.h);
  const w = image.w * scale;
  const h = image.h * scale;
  const x = Math.min(win.x, Math.max(win.x + win.w - w, cx + (image.x - cx) * scale));
  const y = Math.min(win.y, Math.max(win.y + win.h - h, cy + (image.y - cy) * scale));
  state.img = { x, y, w, h };
  Object.assign(element.style, { width: `${w}px`, height: `${h}px`, left: `${x}px`, top: `${y}px` });
}

function fitOknoImage(state, element, win) {
  const { natW: w, natH: h } = state;
  placeOknoImage(state, element, win, { x: win.x + (win.w - w) / 2, y: win.y + (win.h - h) / 2, w, h }, 0);
}

function wireOknoImage(state, card, viewport, element, getWindow, zoomIn, zoomOut) {
  const zoom = factor => {
    if (state.open && !state.busy && state.natW) placeOknoImage(state, element, getWindow(), state.img, factor);
  };
  zoomIn?.addEventListener('click', () => zoom(1.12));
  zoomOut?.addEventListener('click', () => zoom(0.9));
  viewport.addEventListener('wheel', e => {
    e.preventDefault();
    zoom(e.deltaY < 0 ? 1.08 : 0.93);
  }, { passive: false });
  wireImageDrag(viewport, state, e => {
    if (!state.natW) return;
    const rect = card.getBoundingClientRect();
    const img = state.img;
    const edge = detectEdgeHandle(e.clientX - rect.left - img.x, e.clientY - rect.top - img.y, img.w, img.h, 12);
    return { type: edge.handle ? 'img-scale' : 'img-move', x: e.clientX, y: e.clientY, img };
  }, (e, action) => {
    const dy = e.clientY - action.y;
    if (action.type === 'img-scale') {
      placeOknoImage(state, element, getWindow(), action.img, Math.max(0.2, Math.min(5, 1 - dy * 0.003)));
    } else {
      const img = action.img;
      placeOknoImage(state, element, getWindow(), { ...img, x: img.x + e.clientX - action.x, y: img.y + dy });
    }
  });
}

function oknoSelection(state, win) {
  const img = state.img;
  const scale = img.w / state.natW;
  return {
    storedName: state.storedName,
    x: (win.x - img.x) / scale,
    y: (win.y - img.y) / scale,
    w: win.w / scale,
    h: win.h / scale
  };
}

function reflowOkno(state, element, getWindow, layout) {
  if (!state.open || !state.window.h) return;
  state.action = null;
  const before = getWindow();
  layout();
  const after = getWindow();
  if (!before.h || !after.h || !state.natW) return;
  const k = after.h / before.h;
  const img = state.img;
  placeOknoImage(state, element, after, {
    x: after.x + (img.x - before.x) * k, y: after.y + (img.y - before.y) * k,
    w: img.w * k, h: img.h * k
  });
}

const OKNOSCALE_ASPECT = 16 / 9; // базовое соотношение карточки

function layoutOknoScaleWindowInitial() {
  if (!oknoScaleStage || !oknoScaleCard) return;
  const stageRect = oknoScaleStage.getBoundingClientRect();
  if (!stageRect.width || !stageRect.height) return;

  const maxH = stageRect.height * 0.8;
  let h = maxH;
  let w = h * OKNOSCALE_ASPECT * 0.7; // стартовое окно немного уже, чем 16:9
  const maxW = stageRect.width * 0.9;
  if (w > maxW) {
    w = maxW;
    h = w / (OKNOSCALE_ASPECT * 0.7);
  }

  const y = (stageRect.height - h) / 2;

  oknoScaleState.window.y = y;
  oknoScaleState.window.h = h;
  oknoScaleState.window.w = w;

  updateOknoScaleWindowLayout();
}

function updateOknoScaleWindowLayout() {
  if (!oknoScaleStage || !oknoScaleCard) return;
  const stageRect = oknoScaleStage.getBoundingClientRect();
  if (!stageRect.width) return;

  const h = oknoScaleState.window.h;
  const w = oknoScaleState.window.w;
  const left = (stageRect.width - w) / 2;
  const top = oknoScaleState.window.y;

  oknoScaleCard.style.width = `${w}px`;
  oknoScaleCard.style.height = `${h}px`;
  oknoScaleCard.style.borderRadius = `${stageRect.width * 8 / 1920}px`;
  oknoScaleCard.style.left = `${left}px`;
  oknoScaleCard.style.top = `${top}px`;
}

function getOknoScaleWindowRectInCard() {
  if (!oknoScaleCard) return { x: 0, y: 0, w: 0, h: 0 };
  const cardRect = oknoScaleCard.getBoundingClientRect();
  if (!cardRect.width || !cardRect.height) return { x: 0, y: 0, w: 0, h: 0 };
  // Для OknoScale окном считаем всю карточку.
  return { x: 0, y: 0, w: cardRect.width, h: cardRect.height };
}

function openOknoScaleModal() {
  if (!oknoScaleModal || !oknoScaleStage || !oknoScaleCard || !oknoScaleImgViewport || !oknoScaleImg) return;

  if (!lastUpload || !lastUpload.storedName || !lastUpload.originalRelativePath) {
    if (oknoScaleHint) {
      oknoScaleHint.textContent = t('Выберите строку в таблице файлов, затем откройте OknoScale.');
    }
    return;
  }

  oknoScaleState.open = true;
  oknoScaleState.natW = oknoScaleState.natH = 0;
  oknoScaleState.storedName = lastUpload.storedName;
  // Для OknoScale в превью всегда используем исходник upload-original/<storedName>,
  // а не обрезанный upload/*.
  const rel = `upload-original/${lastUpload.storedName}`;
  oknoScaleState.url = withCacheBust(rel, lastUpload.storedName);

  oknoScaleModal.hidden = false;
  if (oknoScaleApplyBtn) oknoScaleApplyBtn.disabled = true;

  if (oknoScaleHint) {
    oknoScaleHint.textContent = t('Двигайте и масштабируйте картинку под окном. Ширину окна можно менять ручками слева/справа.');
  }

  layoutOknoScaleWindowInitial();

  oknoScaleImg.onload = () => {
    oknoScaleState.natW = oknoScaleImg.naturalWidth || 0;
    oknoScaleState.natH = oknoScaleImg.naturalHeight || 0;
    fitOknoImage(oknoScaleState, oknoScaleImg, getOknoScaleWindowRectInCard());
    if (oknoScaleApplyBtn) oknoScaleApplyBtn.disabled = false;
  };

  oknoScaleImg.onerror = () => {
    if (oknoScaleHint) oknoScaleHint.textContent = t('loadError');
  };
  oknoScaleImg.src = oknoScaleState.url;
  oknoScaleImg.alt = lastUpload.originalName || lastUpload.storedName || '';
}

function closeOknoScaleModal() {
  if (!oknoScaleModal) return;
  oknoScaleModal.hidden = true;
  oknoScaleState.open = false;
  oknoScaleState.busy?.abort();
  oknoScaleState.busy = null;
  oknoScaleState.action = null;
  if (oknoScaleImg) {
    oknoScaleImg.onload = oknoScaleImg.onerror = null;
    oknoScaleImg.removeAttribute('src');
    oknoScaleImg.alt = '';
  }
}

function wireOknoScaleUI() {
  if (!oknoScaleModal || !oknoScaleStage || !oknoScaleCard) return;

  // Кнопка инструмента OknoScale
  if (oknoScaleToolBtn) {
    oknoScaleToolBtn.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      openOknoScaleModal();
    });
  }

  wireOknoImage(oknoScaleState, oknoScaleCard, oknoScaleImgViewport, oknoScaleImg,
    getOknoScaleWindowRectInCard, oknoScaleZoomInBtn, oknoScaleZoomOutBtn);

  const close = (e) => {
    if (e) {
      e.preventDefault();
      e.stopPropagation();
    }
    closeOknoScaleModal();
  };

  if (oknoScaleCloseBtn) oknoScaleCloseBtn.addEventListener('click', close);
  if (oknoScaleCancelBtn) oknoScaleCancelBtn.addEventListener('click', close);

  oknoScaleModal.addEventListener('click', (e) => {
    const t = e.target;
    if (t && t.dataset && t.dataset.close) {
      closeOknoScaleModal();
    }
  });

  wireImageDrag(oknoScaleStage, oknoScaleState, e => {
    const side = e.target.dataset.side;
    if (!side || !oknoScaleState.natW) return;
    return {
      type: 'window-resize', side, startX: e.clientX,
      startW: getOknoScaleWindowRectInCard().w, startImg: oknoScaleState.img
    };
  }, (e, action) => {
    if (action.type !== 'window-resize') return;
    const width = oknoScaleStage.getBoundingClientRect().width;
    const delta = (e.clientX - action.startX) * (action.side === 'left' ? -2 : 2);
    oknoScaleState.window.w = Math.max(width * 0.2, Math.min(width * 0.95, action.startW + delta));
    updateOknoScaleWindowLayout();
    const win = getOknoScaleWindowRectInCard();
    // Левый край окна смещается на половину изменения ширины. Фото остаётся на месте.
    const img = action.startImg;
    placeOknoImage(oknoScaleState, oknoScaleImg, win, { ...img, x: img.x + (win.w - action.startW) / 2 });
  });

  oknoScaleApplyBtn?.addEventListener('click', () => {
    if (!oknoScaleState.natW) return;
    const req = oknoSelection(oknoScaleState, getOknoScaleWindowRectInCard());
    saveComposition(oknoScaleState, oknoScaleApplyBtn, oknoScaleHint, 'oknoscale', req,
      'Генерирую OknoScale...', 'oknoScaleCreated', 'oknoScaleError', closeOknoScaleModal);
  });

  window.addEventListener('resize', () => {
    reflowOkno(oknoScaleState, oknoScaleImg, getOknoScaleWindowRectInCard, () => {
      const aspect = oknoScaleState.window.w / oknoScaleState.window.h;
      layoutOknoScaleWindowInitial();
      oknoScaleState.window.w = oknoScaleState.window.h * aspect;
      updateOknoScaleWindowLayout();
    });
  });
}

const OKNOFIX_ASPECT = 16 / 9; // окно 1920x1080
const OKNOFIX_TEMPLATE_W = 1920;
const OKNOFIX_TEMPLATE_H = 1080;
const OKNOFIX_WINDOW_PX = { x: 593, y: 79, w: 735, h: 922 };

function getOknoFixWindowRectInCard() {
  if (!oknoFixCard) return { x: 0, y: 0, w: 0, h: 0 };
  const cardRect = oknoFixCard.getBoundingClientRect();
  if (!cardRect.width || !cardRect.height) return { x: 0, y: 0, w: 0, h: 0 };
  // Для OknoFix окно задаётся по шаблону PNG (фиксированный режим).
  // Вся карточка служит подложкой, а прозрачное окно берётся из OKNOFIX_WINDOW_PX.
  const sx = cardRect.width / OKNOFIX_TEMPLATE_W;
  const sy = cardRect.height / OKNOFIX_TEMPLATE_H;
  const k = (sx + sy) / 2;

  return {
    x: OKNOFIX_WINDOW_PX.x * k,
    y: OKNOFIX_WINDOW_PX.y * k,
    w: OKNOFIX_WINDOW_PX.w * k,
    h: OKNOFIX_WINDOW_PX.h * k
  };
}

function layoutOknoFixWindowInitial() {
  if (!oknoFixStage || !oknoFixCard) return;
  const stageRect = oknoFixStage.getBoundingClientRect();
  if (!stageRect.width || !stageRect.height) return;

  const maxW = stageRect.width * 0.8;
  const maxH = stageRect.height * 0.8;
  // вписываем окно 16:9 в центр с небольшими отступами
  let w = maxW;
  let h = w / OKNOFIX_ASPECT;
  if (h > maxH) {
    h = maxH;
    w = h * OKNOFIX_ASPECT;
  }

  const y = (stageRect.height - h) / 2;

  oknoFixState.window.y = y;
  oknoFixState.window.h = h;
  oknoFixState.window.w = w;

  updateOknoFixWindowLayout();
}

function updateOknoFixWindowLayout() {
  if (!oknoFixStage || !oknoFixCard) return;
  const stageRect = oknoFixStage.getBoundingClientRect();
  if (!stageRect.width) return;
  const h = oknoFixState.window.h;
  const w = oknoFixState.window.w;
  const left = (stageRect.width - w) / 2;
  const top = oknoFixState.window.y;

  oknoFixCard.style.width = `${w}px`;
  oknoFixCard.style.height = `${h}px`;
  oknoFixCard.style.left = `${left}px`;
  oknoFixCard.style.top = `${top}px`;
}

function openOknoFixModal(mode) {
  if (!oknoFixModal || !oknoFixStage || !oknoFixCard || !oknoFixImgViewport || !oknoFixImg) return;

  if (!lastUpload || !lastUpload.storedName || !lastUpload.originalRelativePath) {
    if (oknoFixHint) {
      oknoFixHint.textContent = t('Выберите строку в таблице файлов, затем откройте OknoFix.');
    }
    return;
  }

  oknoFixState.open = true;
  oknoFixState.natW = oknoFixState.natH = 0;
  oknoFixState.mode = mode === 'fix' ? 'fix' : 'experimental';
  oknoFixState.storedName = lastUpload.storedName;
  // Для OknoFix в рабочем поле тоже всегда показываем исходник upload-original/<storedName>.
  const rel = `upload-original/${lastUpload.storedName}`;
  oknoFixState.url = withCacheBust(rel, lastUpload.storedName);

  oknoFixModal.hidden = false;
  if (oknoFixApplyBtn) oknoFixApplyBtn.disabled = true;

  if (oknoFixHint) {
    oknoFixHint.textContent = t('Двигайте и масштабируйте картинку под окном.');
  }

  layoutOknoFixWindowInitial();

  oknoFixImg.onload = () => {
    oknoFixState.natW = oknoFixImg.naturalWidth || 0;
    oknoFixState.natH = oknoFixImg.naturalHeight || 0;
    fitOknoImage(oknoFixState, oknoFixImg, getOknoFixWindowRectInCard());
    if (oknoFixApplyBtn) oknoFixApplyBtn.disabled = false;
  };

  oknoFixImg.onerror = () => {
    if (oknoFixHint) oknoFixHint.textContent = t('loadError');
  };
  oknoFixImg.src = oknoFixState.url;
  oknoFixImg.alt = lastUpload.originalName || lastUpload.storedName || '';
}

function closeOknoFixModal() {
  if (!oknoFixModal) return;
  oknoFixModal.hidden = true;
  oknoFixState.open = false;
  oknoFixState.busy?.abort();
  oknoFixState.busy = null;
  oknoFixState.action = null;
  if (oknoFixImg) {
    oknoFixImg.onload = oknoFixImg.onerror = null;
    oknoFixImg.removeAttribute('src');
    oknoFixImg.alt = '';
  }
}

function wireOknoFixUI() {
  if (!oknoFixModal || !oknoFixStage || !oknoFixCard) return;

  // Только OknoFix (фиксированный шаблон) живёт в этой модалке.
  if (oknoFixToolBtn) {
    oknoFixToolBtn.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      openOknoFixModal('fix');
    });
  }

  wireOknoImage(oknoFixState, oknoFixCard, oknoFixImgViewport, oknoFixImg,
    getOknoFixWindowRectInCard, oknoFixZoomInBtn, oknoFixZoomOutBtn);

  // Ctrl+0 — вписать изображение заново
  document.addEventListener('keydown', (e) => {
    if (!oknoFixState.open) return;
    if ((e.key === '0' || e.code === 'Digit0') && e.ctrlKey && !e.altKey && !e.metaKey) {
      e.preventDefault();
      fitOknoImage(oknoFixState, oknoFixImg, getOknoFixWindowRectInCard());
    }
  });

  const close = (e) => {
    if (e) {
      e.preventDefault();
      e.stopPropagation();
    }
    closeOknoFixModal();
  };

  if (oknoFixCloseBtn) oknoFixCloseBtn.addEventListener('click', close);
  if (oknoFixCancelBtn) oknoFixCancelBtn.addEventListener('click', close);

  oknoFixModal.addEventListener('click', (e) => {
    const t = e.target;
    if (t && t.dataset && t.dataset.close) {
      closeOknoFixModal();
    }
  });

  oknoFixApplyBtn?.addEventListener('click', () => {
    if (!oknoFixState.natW) return;
    const req = oknoSelection(oknoFixState, getOknoFixWindowRectInCard());
    saveComposition(oknoFixState, oknoFixApplyBtn, oknoFixHint, 'oknofix', req,
      'Генерирую OknoFix...', 'oknoFixCreated', 'oknoFixError', closeOknoFixModal);
  });

  window.addEventListener('resize', () => {
    reflowOkno(oknoFixState, oknoFixImg, getOknoFixWindowRectInCard, layoutOknoFixWindowInitial);
  });
}

function initOknoTools() {
  wireOknoScaleUI();
  wireOknoFixUI();
}

if (document.readyState === 'loading') {
  document.addEventListener('DOMContentLoaded', initOknoTools, { once: true });
} else {
  initOknoTools();
}
