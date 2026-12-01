// Product quick view — one modal shared by every product card.
(function () {
  'use strict';

  var modalEl = document.getElementById('quickViewModal');
  if (!modalEl) return;

  var loadingEl = modalEl.querySelector('[data-qv-loading]');
  var errorEl = modalEl.querySelector('[data-qv-error]');
  var contentEl = modalEl.querySelector('[data-qv-content]');
  var imageEl = modalEl.querySelector('[data-qv-image]');
  var discountEl = modalEl.querySelector('[data-qv-discount]');
  var titleEl = modalEl.querySelector('[data-qv-title]');
  var ratingEl = modalEl.querySelector('[data-qv-rating]');
  var priceEl = modalEl.querySelector('[data-qv-price]');
  var originalEl = modalEl.querySelector('[data-qv-original]');
  var descEl = modalEl.querySelector('[data-qv-desc]');
  var attrsEl = modalEl.querySelector('[data-qv-attrs]');
  var optionsEl = modalEl.querySelector('[data-qv-options]');
  var deliveryEl = modalEl.querySelector('[data-qv-delivery]');
  var stockEl = modalEl.querySelector('[data-qv-stock]');
  var qtyEl = modalEl.querySelector('[data-qv-qty]');
  var qtyInput = modalEl.querySelector('[data-qv-qty-input]');
  var addBtn = modalEl.querySelector('[data-qv-add]');
  var selectLink = modalEl.querySelector('[data-qv-select]');
  var outBtn = modalEl.querySelector('[data-qv-out]');
  var detailsLink = modalEl.querySelector('[data-qv-details]');

  var cache = Object.create(null);
  var modal = null;
  var current = null;
  var lastTrigger = null;

  function by(selector) {
    return modalEl.querySelector(selector);
  }

  function showState(state) {
    if (loadingEl) loadingEl.hidden = state !== 'loading';
    if (errorEl) errorEl.hidden = state !== 'error';
    if (contentEl) contentEl.hidden = state !== 'ready';
  }

  function money(value) {
    return 'PKR ' + Math.round(Number(value) || 0).toLocaleString('en-US');
  }

  function setText(el, text) {
    if (el) el.textContent = text || '';
  }

  function show(el, visible) {
    if (el) el.hidden = !visible;
  }

  function chipRow(label, values) {
    if (!values || !values.length) return null;

    var row = document.createElement('div');
    row.className = 'ac-qv-opt';

    var labelEl = document.createElement('span');
    labelEl.className = 'ac-qv-opt-label';
    labelEl.textContent = label;

    var chips = document.createElement('div');
    chips.className = 'ac-qv-chip-row';
    values.forEach(function (value) {
      var chip = document.createElement('span');
      chip.className = 'ac-qv-chip';
      chip.textContent = value;
      chips.appendChild(chip);
    });

    row.appendChild(labelEl);
    row.appendChild(chips);
    return row;
  }

  function renderRating(product) {
    if (!ratingEl) return;
    ratingEl.textContent = '';
    ratingEl.removeAttribute('aria-label');

    if (!product.reviewCount) {
      var empty = document.createElement('span');
      empty.className = 'ac-qv-muted';
      empty.textContent = 'No reviews yet';
      ratingEl.appendChild(empty);
      return;
    }

    var stars = document.createElement('span');
    stars.className = 'ac-qv-stars';
    stars.setAttribute('aria-hidden', 'true');
    for (var i = 1; i <= 5; i++) {
      var icon = document.createElement('i');
      var diff = product.rating - i;
      icon.className = 'bi ' + (diff >= 0 ? 'bi-star-fill' : diff >= -0.5 ? 'bi-star-half' : 'bi-star');
      stars.appendChild(icon);
    }

    var text = document.createElement('span');
    text.textContent = product.rating.toFixed(1) + ' (' + product.reviewCount + ')';

    ratingEl.appendChild(stars);
    ratingEl.appendChild(text);
    ratingEl.setAttribute('aria-label',
      'Rated ' + product.rating.toFixed(1) + ' out of 5 from ' + product.reviewCount + ' reviews');
  }

  function renderAttrChips(product) {
    if (!attrsEl) return;
    attrsEl.textContent = '';

    var values = [];
    if (product.fabric) values.push(product.fabric);
    if (product.stitchedType) values.push(product.stitchedType);
    if (product.pieces) values.push(product.pieces + '-Piece');
    if (product.brand) values.push(product.brand);

    values.forEach(function (value) {
      var chip = document.createElement('span');
      chip.className = 'ac-qv-chip';
      chip.textContent = value;
      attrsEl.appendChild(chip);
    });

    show(attrsEl, values.length > 0);
  }

  function renderOptions(product) {
    if (!optionsEl) return;
    optionsEl.textContent = '';

    var rows = [];
    if (product.colors && product.colors.length) rows.push(chipRow('Colors', product.colors));
    if (product.sizes && product.sizes.length) rows.push(chipRow('Sizes', product.sizes));

    rows.forEach(function (row) {
      if (row) optionsEl.appendChild(row);
    });

    show(optionsEl, rows.length > 0);
  }

  function renderActions(product) {
    show(qtyEl, false);
    show(addBtn, false);
    show(selectLink, false);
    show(outBtn, false);

    if (!product.inStock) {
      show(outBtn, true);
      return;
    }

    if (product.hasOptions) {
      if (selectLink) selectLink.href = product.detailUrl;
      show(selectLink, true);
      return;
    }

    if (qtyInput) {
      qtyInput.value = '1';
      qtyInput.max = String(Math.max(1, Math.min(product.stock, 10)));
    }
    show(qtyEl, true);
    show(addBtn, true);
  }

  function render(product) {
    current = product;

    if (imageEl) {
      imageEl.src = product.image || '/images/placeholder.jpg';
      if (product.imageSrcset) imageEl.srcset = product.imageSrcset;
      else imageEl.removeAttribute('srcset');
      imageEl.alt = product.name || 'Product';
    }

    if (discountEl) {
      discountEl.textContent = product.discount > 0 ? '-' + product.discount + '%' : '';
      show(discountEl, product.discount > 0);
    }

    setText(titleEl, product.name);
    setText(by('[data-qv-cat]'), [product.season, product.category].filter(Boolean).join(' · '));
    renderRating(product);

    setText(priceEl, money(product.price));
    if (originalEl) {
      originalEl.textContent = product.discount > 0 ? money(product.originalPrice) : '';
      show(originalEl, product.discount > 0);
    }

    if (descEl) {
      descEl.textContent = product.description || '';
      descEl.hidden = !product.description;
    }

    renderAttrChips(product);
    renderOptions(product);

    if (deliveryEl) {
      if (product.freeDelivery) {
        deliveryEl.textContent = 'Free delivery';
      } else if (Number(product.deliveryCharge) > 0) {
        deliveryEl.textContent = 'Delivery ' + money(product.deliveryCharge);
      } else {
        deliveryEl.textContent = 'Delivery charge confirmed at checkout';
      }
    }

    if (stockEl) {
      stockEl.className = 'ac-qv-stock';
      if (!product.inStock) {
        stockEl.textContent = 'Out of stock';
        stockEl.classList.add('is-out');
      } else if (product.stock <= 5) {
        stockEl.textContent = 'Only ' + product.stock + ' left in stock';
        stockEl.classList.add('is-low');
      } else {
        stockEl.textContent = 'In stock — ready to ship';
        stockEl.classList.add('is-in');
      }
    }

    if (detailsLink) detailsLink.href = product.detailUrl;
    renderActions(product);
  }

  function fetchProduct(id) {
    if (cache[id]) return Promise.resolve(cache[id]);

    return fetch('/Products/QuickView/' + encodeURIComponent(id), {
      credentials: 'same-origin',
      headers: {
        'Accept': 'application/json',
        'X-Requested-With': 'XMLHttpRequest'
      }
    }).then(function (res) {
      if (!res.ok) throw new Error('HTTP ' + res.status);
      return res.json();
    }).then(function (data) {
      if (!data || !data.ok) throw new Error('Product not found');
      cache[id] = data;
      return data;
    });
  }

  function load(id) {
    modalEl.dataset.qvId = id;
    showState('loading');

    return fetchProduct(id).then(function (product) {
      if (modalEl.dataset.qvId !== id) return;
      render(product);
      showState('ready');
    }).catch(function () {
      if (modalEl.dataset.qvId !== id) return;
      showState('error');
    });
  }

  function open(id, trigger) {
    if (!window.bootstrap || !window.bootstrap.Modal) return;

    modal = window.bootstrap.Modal.getOrCreateInstance(modalEl);
    lastTrigger = trigger || null;
    current = null;
    if (titleEl) titleEl.textContent = 'Loading…';
    modal.show();
    load(String(id));
  }

  function step(delta) {
    if (!qtyInput) return;
    var max = parseInt(qtyInput.max, 10) || 1;
    var value = parseInt(qtyInput.value, 10) || 1;
    qtyInput.value = String(Math.min(max, Math.max(1, value + delta)));
  }

  document.addEventListener('click', function (e) {
    var trigger = e.target.closest ? e.target.closest('[data-quick-view]') : null;
    if (!trigger) return;
    if (e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;

    e.preventDefault();
    open(trigger.getAttribute('data-quick-view'), trigger);
  });

  var minus = by('[data-qv-minus]');
  var plus = by('[data-qv-plus]');
  if (minus) minus.addEventListener('click', function () { step(-1); });
  if (plus) plus.addEventListener('click', function () { step(1); });

  if (qtyInput) {
    qtyInput.addEventListener('change', function () {
      var max = parseInt(qtyInput.max, 10) || 1;
      var value = parseInt(qtyInput.value, 10) || 1;
      qtyInput.value = String(Math.min(max, Math.max(1, value)));
    });
  }

  if (addBtn) {
    addBtn.addEventListener('click', function () {
      if (!current || addBtn.disabled) return;

      if (typeof window.acAddToCart !== 'function') {
        window.location.href = current.detailUrl;
        return;
      }

      var quantity = Math.max(1, parseInt(qtyInput ? qtyInput.value : '1', 10) || 1);
      addBtn.disabled = true;

      window.acAddToCart({
        productId: current.id,
        quantity: quantity,
        size: '',
        color: ''
      }).then(function (result) {
        if (result && result.ok && modal) modal.hide();
      }).finally(function () {
        addBtn.disabled = false;
      });
    });
  }

  var retry = by('[data-qv-retry]');
  if (retry) {
    retry.addEventListener('click', function () {
      var id = modalEl.dataset.qvId;
      if (!id) return;
      delete cache[id];
      load(id);
    });
  }

  modalEl.addEventListener('hidden.bs.modal', function () {
    modalEl.dataset.qvId = '';
    current = null;
    if (lastTrigger && document.contains(lastTrigger)) {
      lastTrigger.focus({ preventScroll: true });
    }
    lastTrigger = null;
  });
})();
