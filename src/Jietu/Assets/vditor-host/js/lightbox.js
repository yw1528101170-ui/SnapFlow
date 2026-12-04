let gallery = [];
let activeIdx = 0;
let zoom = 1;
let panX = 0;
let panY = 0;
let dragging = false;
let dragStartX = 0;
let dragStartY = 0;
let originX = 0;
let originY = 0;

function dialogEl() {
  return document.getElementById("sfLightbox");
}

function imgEl() {
  return document.getElementById("sfLightboxImg");
}

export function isLightboxOpen() {
  const dlg = dialogEl();
  return Boolean(dlg && (dlg.open || dlg.classList.contains("sf-open")));
}

export function openLightboxForImage(targetImg) {
  const dlg = dialogEl();
  const img = imgEl();
  if (!dlg || !img || !targetImg || !targetImg.src) {
    return;
  }

  const article = document.getElementById("sfReader");
  const all = article
    ? Array.from(article.querySelectorAll("img")).filter((n) => n.src && !n.classList.contains("sf-img-fail"))
    : [targetImg];

  gallery = all.length ? all : [targetImg];
  activeIdx = Math.max(0, gallery.indexOf(targetImg));

  showSlide(activeIdx);

  if (typeof dlg.showModal === "function") {
    if (!dlg.open) {
      dlg.showModal();
    }
  } else {
    dlg.setAttribute("open", "");
    dlg.classList.add("sf-open");
  }
}

export function closeLightbox() {
  const dlg = dialogEl();
  if (!dlg) {
    return;
  }
  if (typeof dlg.close === "function" && dlg.open) {
    dlg.close();
  } else {
    dlg.removeAttribute("open");
    dlg.classList.remove("sf-open");
    cleanupState();
  }
}

function cleanupState() {
  dragging = false;
  const img = imgEl();
  if (img) {
    img.classList.remove("is-dragging", "is-zoomed");
    img.removeAttribute("src");
    img.style.transform = "";
  }
  gallery = [];
  resetZoom();
}

function showSlide(index) {
  if (!gallery.length) {
    return;
  }
  activeIdx = (index + gallery.length) % gallery.length;
  const node = gallery[activeIdx];
  const img = imgEl();
  if (img) {
    img.src = node.src;
    img.alt = node.alt || "";
  }
  resetZoom();
  updateMeta(node);
}

function updateMeta(node) {
  const idxEl = document.getElementById("sfLbIndex");
  const capEl = document.getElementById("sfLbCaption");
  const prevBtn = document.getElementById("sfLbPrev");
  const nextBtn = document.getElementById("sfLbNext");

  if (idxEl) {
    idxEl.textContent = `${activeIdx + 1} / ${gallery.length}`;
  }
  if (capEl) {
    const alt = (node.alt || "").trim();
    const dim = node.naturalWidth && node.naturalHeight
      ? `${node.naturalWidth} × ${node.naturalHeight}`
      : "";
    capEl.textContent = [alt, dim].filter(Boolean).join(" · ") || "图片预览";
  }
  const single = gallery.length <= 1;
  if (prevBtn) {
    prevBtn.disabled = single;
  }
  if (nextBtn) {
    nextBtn.disabled = single;
  }
}

function applyTransform() {
  const img = imgEl();
  const zoomLabel = document.getElementById("sfLbZoomLabel");
  if (img) {
    img.classList.toggle("is-zoomed", zoom > 1);
    img.style.transform = `translate(${panX}px, ${panY}px) scale(${zoom})`;
  }
  if (zoomLabel) {
    zoomLabel.textContent = Math.round(zoom * 100) + "%";
  }
}

function resetZoom() {
  zoom = 1;
  panX = 0;
  panY = 0;
  applyTransform();
}

function stepZoom(delta) {
  zoom = Math.min(4, Math.max(0.25, Number((zoom + delta).toFixed(2))));
  if (zoom <= 1) {
    panX = 0;
    panY = 0;
  }
  applyTransform();
}

export function initLightboxEvents() {
  const dlg = dialogEl();
  const stage = document.getElementById("sfLbStage");
  const img = imgEl();
  if (!dlg) {
    return;
  }

  dlg.addEventListener("close", cleanupState);

  const bind = (id, fn) => {
    const el = document.getElementById(id);
    if (el) {
      el.addEventListener("click", (e) => {
        e.stopPropagation();
        fn();
      });
    }
  };

  bind("sfLbClose", closeLightbox);
  bind("sfLbPrev", () => showSlide(activeIdx - 1));
  bind("sfLbNext", () => showSlide(activeIdx + 1));
  bind("sfLbZoomIn", () => stepZoom(0.25));
  bind("sfLbZoomOut", () => stepZoom(-0.25));
  bind("sfLbReset", () => {
    if (zoom === 1) {
      const natural = img && img.naturalWidth && img.clientWidth ? img.naturalWidth / img.clientWidth : 1;
      zoom = natural > 1.05 ? Math.min(4, Number(natural.toFixed(2))) : 2;
      applyTransform();
    } else {
      resetZoom();
    }
  });

  if (stage) {
    let stagePressed = false;
    stage.addEventListener(
      "wheel",
      (e) => {
        e.preventDefault();
        stepZoom(e.deltaY < 0 ? 0.15 : -0.15);
      },
      { passive: false }
    );

    stage.addEventListener("pointerdown", (e) => {
      stagePressed = e.target === stage;
    });

    stage.addEventListener("click", (e) => {
      if (stagePressed && e.target === stage) {
        closeLightbox();
      }
      stagePressed = false;
    });
  }

  if (img) {
    img.draggable = false;
    img.addEventListener("load", () => {
      if (gallery[activeIdx]) {
        updateMeta(img);
      }
    });
    img.addEventListener("dblclick", (e) => {
      e.stopPropagation();
      if (zoom === 1) {
        zoom = 2;
      } else {
        resetZoom();
      }
      applyTransform();
    });

    img.addEventListener("pointerdown", (e) => {
      if (zoom <= 1) {
        return;
      }
      dragging = true;
      dragStartX = e.clientX;
      dragStartY = e.clientY;
      originX = panX;
      originY = panY;
      img.classList.add("is-dragging");
      if (img.setPointerCapture) {
        try {
          img.setPointerCapture(e.pointerId);
        } catch {
          // 忽略
        }
      }
    });

    img.addEventListener("pointermove", (e) => {
      if (!dragging) {
        return;
      }
      panX = originX + (e.clientX - dragStartX);
      panY = originY + (e.clientY - dragStartY);
      applyTransform();
    });

    const endDrag = () => {
      dragging = false;
      img.classList.remove("is-dragging");
    };
    img.addEventListener("pointerup", endDrag);
    img.addEventListener("pointercancel", endDrag);
  }

  dlg.addEventListener("keydown", (e) => {
    if (e.key === "ArrowLeft") {
      e.preventDefault();
      showSlide(activeIdx - 1);
    } else if (e.key === "ArrowRight") {
      e.preventDefault();
      showSlide(activeIdx + 1);
    } else if (e.key === "+" || e.key === "=") {
      e.preventDefault();
      stepZoom(0.25);
    } else if (e.key === "-") {
      e.preventDefault();
      stepZoom(-0.25);
    } else if (e.key === "0") {
      e.preventDefault();
      resetZoom();
    }
  });
}
