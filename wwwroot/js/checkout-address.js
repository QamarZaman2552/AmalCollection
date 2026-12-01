// Checkout saved addresses: picking a saved card fills the delivery form.
(function () {
  'use strict';

  var cards = document.querySelectorAll('.co-saved-card');
  var inputs = document.querySelectorAll('input[data-saved-address]');
  if (!inputs.length) return;

  var fields = {
    firstName: document.getElementById('firstName'),
    lastName: document.getElementById('lastName'),
    phone: document.getElementById('phone'),
    address: document.getElementById('address'),
    city: document.getElementById('city'),
    postalCode: document.getElementById('postalCode'),
    country: document.getElementById('country')
  };

  function setValue(el, value) {
    if (!el) return;
    el.value = value || '';
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
  }

  function fill(input) {
    var fullName = (input.getAttribute('data-fullname') || '').trim();
    var parts = fullName.split(/\s+/);
    var first = parts.shift() || '';
    var last = parts.join(' ');

    setValue(fields.firstName, first);
    setValue(fields.lastName, last);
    setValue(fields.phone, input.getAttribute('data-phone'));
    setValue(fields.address, input.getAttribute('data-address'));
    setValue(fields.city, input.getAttribute('data-city'));
    setValue(fields.postalCode, input.getAttribute('data-postal'));

    if (fields.country) {
      var country = input.getAttribute('data-country') || 'Pakistan';
      var exists = Array.prototype.some.call(fields.country.options, function (option) {
        return option.value === country;
      });
      setValue(fields.country, exists ? country : 'Pakistan');
    }
  }

  function clearAddress() {
    setValue(fields.address, '');
    setValue(fields.city, '');
    setValue(fields.postalCode, '');
    if (fields.address) fields.address.focus();
  }

  function syncCards() {
    cards.forEach(function (card) {
      var input = card.querySelector('input[data-saved-address]');
      card.classList.toggle('is-selected', !!(input && input.checked));
    });
  }

  inputs.forEach(function (input) {
    input.addEventListener('change', function () {
      syncCards();
      if (input.hasAttribute('data-saved-new')) {
        clearAddress();
      } else {
        fill(input);
      }
    });
  });

  syncCards();
})();
