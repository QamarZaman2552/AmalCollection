// Checkout coupon: apply/remove without leaving the page, with a no-JS form fallback.
(function () {
  'use strict';

  var form = document.getElementById('couponForm');
  var removeForm = document.getElementById('removeCouponForm');
  if (!form && !removeForm) return;

  var input = document.getElementById('couponCode');
  var applyBtn = document.getElementById('couponApplyBtn');
  var appliedBox = document.getElementById('couponApplied');
  var appliedCode = document.getElementById('appliedCode');
  var msg = document.getElementById('couponMsg');
  var discountRow = document.getElementById('discountRow');
  var discountValue = document.getElementById('discountValue');
  var discountCode = document.getElementById('discountCode');
  var grandTotalValue = document.getElementById('grandTotalValue');
  var summaryTotal = document.getElementById('summaryTotal');
  var mobileTotal = document.getElementById('mobileTotal');

  function money(value) {
    var amount = Number(value) || 0;
    return 'PKR ' + amount.toLocaleString('en-PK', { maximumFractionDigits: 0 });
  }

  function setMessage(text, type) {
    if (!msg) return;
    msg.textContent = text || '';
    msg.className = 'co-coupon-msg' + (type ? ' ' + type : '');
  }

  function setBusy(button, busy, label) {
    if (!button) return;
    button.disabled = busy;
    button.textContent = label;
  }

  function updateTotals(data) {
    if (typeof data.total === 'number') {
      var text = money(data.total);
      if (grandTotalValue) grandTotalValue.textContent = text;
      if (summaryTotal) summaryTotal.textContent = text;
      if (mobileTotal) mobileTotal.textContent = text;
    }

    if (discountRow) {
      var on = typeof data.discount === 'number' && data.discount > 0;
      discountRow.classList.toggle('d-none', !on);
      if (on && discountValue) discountValue.textContent = '− ' + money(data.discount);
      if (discountCode) discountCode.textContent = data.code ? '(' + data.code + ')' : '';
    }
  }

  function request(url, body) {
    return fetch(url, {
      method: 'POST',
      body: body,
      credentials: 'same-origin',
      headers: {
        'X-Requested-With': 'XMLHttpRequest',
        'Accept': 'application/json'
      }
    }).then(function (response) {
      if (!response.ok) throw new Error('HTTP ' + response.status);
      return response.json();
    });
  }

  function showApplied(code) {
    if (form) form.classList.add('d-none');
    if (appliedBox) appliedBox.classList.remove('d-none');
    if (appliedCode) appliedCode.textContent = code || '';
  }

  function showForm() {
    if (appliedBox) appliedBox.classList.add('d-none');
    if (form) form.classList.remove('d-none');
  }

  if (form) {
    form.addEventListener('submit', function (event) {
      event.preventDefault();

      var code = input ? input.value.trim() : '';
      if (!code) {
        setMessage('Enter a coupon code first.', 'error');
        if (input) input.focus();
        return;
      }

      setBusy(applyBtn, true, 'Applying…');
      setMessage('', '');

      request(form.action, new FormData(form))
        .then(function (data) {
          if (!data.ok) {
            setMessage(data.message || 'That coupon could not be applied.', 'error');
            return;
          }
          updateTotals(data);
          showApplied(data.code);
          setMessage(data.message || 'Coupon applied.', 'success');
        })
        .catch(function () {
          setMessage('Could not apply the coupon. Please try again.', 'error');
        })
        .finally(function () {
          setBusy(applyBtn, false, 'Apply');
        });
    });
  }

  if (removeForm) {
    removeForm.addEventListener('submit', function (event) {
      event.preventDefault();
      var button = removeForm.querySelector('button[type="submit"]');
      setBusy(button, true, 'Removing…');
      setMessage('', '');

      request(removeForm.action, new FormData(removeForm))
        .then(function (data) {
          if (!data.ok) {
            setMessage(data.message || 'Could not remove the coupon.', 'error');
            return;
          }
          updateTotals(data);
          showForm();
          if (input) input.value = '';
          setMessage(data.message || 'Coupon removed.', 'success');
          if (input) input.focus();
        })
        .catch(function () {
          setMessage('Could not remove the coupon. Please try again.', 'error');
        })
        .finally(function () {
          setBusy(button, false, 'Remove');
        });
    });
  }
})();
