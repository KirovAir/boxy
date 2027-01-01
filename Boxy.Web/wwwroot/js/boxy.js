// Boxy - small site-wide behaviours shared across every page.
//
//   Boxy.confirm(message, opts) -> Promise<boolean>   a themed replacement for window.confirm
//   Boxy.lightbox(slug, kind)                          preview an image/video in an overlay
//
// Plus delegated handlers so markup stays declarative:
//   <form data-confirm="…">           asks before it submits
//   <li data-lightbox data-slug data-kind>   opens a preview when the row (not a control) is clicked
//   <div data-profile-help="selectId">       shows the [data-profile] block matching that select
(function () {
    'use strict';

    var Boxy = window.Boxy = window.Boxy || {};

    // The page's language for an English text, with {0}, {1} filled in. See _ScriptTexts.cshtml.
    var t = Boxy.t = function (text) {
        var args = arguments;
        return ((window.BoxyTexts || {})[text] || text).replace(/\{(\d)\}/g, function (_, i) {
            return args[+i + 1];
        });
    };

    // ── Themed confirm ───────────────────────────────────────────────────────
    // Resolves true if the user confirms, false otherwise. Escape or a backdrop
    // click cancels; the confirm button is focused so Enter accepts, like the
    // native dialog it replaces.
    Boxy.confirm = function (message, opts) {
        opts = opts || {};
        var title = opts.title || t('Are you sure?');
        var confirmLabel = opts.confirmLabel || t('Delete');
        var danger = opts.danger !== false;

        return new Promise(function (resolve) {
            var lastFocus = document.activeElement;
            var backdrop = document.createElement('div');
            backdrop.className = 'bx-modal-backdrop';
            backdrop.setAttribute('role', 'dialog');
            backdrop.setAttribute('aria-modal', 'true');

            var modal = document.createElement('div');
            modal.className = 'bx-modal';

            var h = document.createElement('div');
            h.className = 'bx-modal__title';
            h.textContent = title;

            var p = document.createElement('div');
            p.className = 'bx-modal__msg';
            p.textContent = message;

            var actions = document.createElement('div');
            actions.className = 'bx-modal__actions';

            var cancel = document.createElement('button');
            cancel.type = 'button';
            cancel.className = 'btn btn-light';
            cancel.textContent = t('Cancel');

            var ok = document.createElement('button');
            ok.type = 'button';
            ok.className = 'btn ' + (danger ? 'btn-danger' : 'btn-primary');
            ok.textContent = confirmLabel;

            actions.appendChild(cancel);
            actions.appendChild(ok);
            modal.appendChild(h);
            modal.appendChild(p);
            modal.appendChild(actions);
            backdrop.appendChild(modal);

            function done(result) {
                document.removeEventListener('keydown', onKey, true);
                backdrop.remove();
                if (lastFocus && lastFocus.focus) {
                    try {
                        lastFocus.focus();
                    } catch (e) {
                    }
                }
                resolve(result);
            }

            function onKey(e) {
                if (e.key === 'Escape') {
                    e.preventDefault();
                    done(false);
                } else if (e.key === 'Tab') {
                    // Trap focus between the two buttons.
                    e.preventDefault();
                    (document.activeElement === ok ? cancel : ok).focus();
                }
            }

            cancel.addEventListener('click', function () {
                done(false);
            });
            ok.addEventListener('click', function () {
                done(true);
            });
            backdrop.addEventListener('click', function (e) {
                if (e.target === backdrop) done(false);
            });
            document.addEventListener('keydown', onKey, true);

            document.body.appendChild(backdrop);
            ok.focus();
        });
    };

    // Any form carrying data-confirm asks first, then submits natively (so the
    // antiforgery token and normal redirect flow are untouched).
    document.addEventListener('submit', function (e) {
        var form = e.target;
        if (!(form instanceof HTMLFormElement)) return;
        var message = form.getAttribute('data-confirm');
        if (!message) return;
        e.preventDefault();
        Boxy.confirm(message, {
            title: form.getAttribute('data-confirm-title') || undefined,
            confirmLabel: form.getAttribute('data-confirm-label') || undefined,
            danger: form.getAttribute('data-confirm-danger') !== 'false'
        }).then(function (okd) {
            // form.submit() bypasses this listener, so there's no recursion.
            if (okd) form.submit();
        });
    }, true);

    // ── Lightbox ─────────────────────────────────────────────────────────────
    // Image/video preview in an overlay; anything else opens in a new tab.
    Boxy.lightbox = function (slug, kind) {
        if (kind !== 'image' && kind !== 'video') {
            window.open('/f/' + slug, '_blank', 'noopener');
            return;
        }
        var ov = document.createElement('div');
        ov.className = 'bx-lightbox';
        var media = kind === 'image'
            ? '<img src="/f/' + slug + '" alt="">'
            : '<video src="/f/' + slug + '" controls autoplay playsinline></video>';
        ov.innerHTML = '<button type="button" class="bx-close" aria-label="Close">×</button>' + media;

        function close() {
            var v = ov.querySelector('video');
            if (v) {
                try {
                    v.pause();
                } catch (e) {
                }
            }
            ov.remove();
            document.removeEventListener('keydown', onKey);
        }

        function onKey(e) {
            if (e.key === 'Escape') close();
        }

        ov.addEventListener('click', function (e) {
            if (e.target === ov || e.target.classList.contains('bx-close')) close();
        });
        document.addEventListener('keydown', onKey);
        document.body.appendChild(ov);
    };

    // Click a row marked data-lightbox to preview it - but let its own controls
    // (download link, delete button/form) work normally.
    document.addEventListener('click', function (e) {
        var row = e.target.closest('[data-lightbox]');
        if (!row) return;
        if (e.target.closest('a, button, form, input, label, [data-geo]')) return;
        var slug = row.getAttribute('data-slug');
        if (!slug) return;
        Boxy.lightbox(slug, row.getAttribute('data-kind') || 'file');
    });

    // ── Copy to clipboard ─────────────────────────────────────────────────────
    // <button data-copy="text"> copies and shows brief feedback. An icon-only button swaps its icon.
    document.addEventListener('click', function (e) {
        var btn = e.target.closest('[data-copy]');
        if (!btn) return;
        e.preventDefault();
        var text = btn.getAttribute('data-copy');
        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(function () {
                copyFeedback(btn);
            }, function () {
                legacyCopy(text);
                copyFeedback(btn);
            });
        } else {
            legacyCopy(text);
            copyFeedback(btn);
        }
    });

    function copyFeedback(btn) {
        if (btn.dataset.copyBusy) return;
        btn.dataset.copyBusy = '1';
        var original = btn.innerHTML;
        btn.classList.add('is-copied');
        if (btn.textContent.trim()) {
            btn.textContent = t('Copied');
        } else {
            btn.innerHTML = '<i class="bi bi-check-lg fs-5"></i>';
        }
        setTimeout(function () {
            btn.innerHTML = original;
            btn.classList.remove('is-copied');
            delete btn.dataset.copyBusy;
        }, 1400);
    }

    function legacyCopy(text) {
        try {
            var ta = document.createElement('textarea');
            ta.value = text;
            ta.style.cssText = 'position:fixed;top:0;opacity:0';
            document.body.appendChild(ta);
            ta.focus();
            ta.select();
            document.execCommand('copy');
            ta.remove();
        } catch (e) {
        }
    }

    // ── Menus ────────────────────────────────────────────────────────────────
    // A <details class="menu"> closes on a click elsewhere or Escape, like a real menu.
    document.addEventListener('click', function (e) {
        document.querySelectorAll('.menu[open]').forEach(function (menu) {
            if (!menu.contains(e.target)) menu.open = false;
        });
    });

    document.addEventListener('keydown', function (e) {
        if (e.key !== 'Escape') return;
        document.querySelectorAll('.menu[open]').forEach(function (menu) {
            menu.open = false;
            menu.querySelector('summary').focus();
        });
    });

    // ── Hover preview ────────────────────────────────────────────────────────
    // Resting on a video's thumbnail plays it muted in place. Mouse only, and not on data saver or reduced motion.
    var saveData = navigator.connection && navigator.connection.saveData;
    if (!saveData && window.matchMedia('(hover: hover) and (prefers-reduced-motion: no-preference)').matches) {
        document.querySelectorAll('[data-hover-video]:not([data-hover-video=""])').forEach(function (thumb) {
            var timer = null, video = null;

            function stop() {
                clearTimeout(timer);
                if (!video) return;
                video.removeAttribute('src');
                video.load(); // drops the connection
                video.remove();
                video = null;
            }

            thumb.addEventListener('mouseenter', function () {
                timer = setTimeout(function () {
                    video = document.createElement('video');
                    video.muted = true;
                    video.loop = true;
                    video.playsInline = true;
                    video.className = 'share-card__preview';
                    video.src = thumb.getAttribute('data-hover-video');
                    video.addEventListener('playing', function () {
                        this.classList.add('is-playing');
                    });
                    thumb.appendChild(video);
                    video.play().catch(stop);
                }, 250);
            });
            thumb.addEventListener('mouseleave', stop);
        });
    }

    // ── Where-from popover ─────────────────────────────────────────────────────
    // <span data-geo data-geo-ip data-geo-place data-geo-provider> opens the visitor's city,
    // provider and IP on click, with the IP as a copy button (the data-copy handler above does
    // the copying). Used by the view log's time chips and the drop-off rows.
    var geoPop = null;

    function closeGeo() {
        if (geoPop) {
            geoPop.remove();
            geoPop = null;
        }
    }

    function openGeo(trigger) {
        closeGeo();
        geoPop = document.createElement('div');
        geoPop.className = 'geo-pop';
        geoPop.trigger = trigger;

        var where = [trigger.getAttribute('data-geo-place'), trigger.getAttribute('data-geo-provider')]
            .filter(function (s) { return s; }).join(' · ');
        if (where) {
            var line = document.createElement('div');
            line.textContent = where;
            geoPop.appendChild(line);
        }

        var ip = trigger.getAttribute('data-geo-ip');
        if (ip) {
            var btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'geo-pop__ip mono';
            btn.setAttribute('data-copy', ip);
            btn.setAttribute('aria-label', 'Copy IP ' + ip);
            btn.textContent = ip + ' ';
            var icon = document.createElement('i');
            icon.className = 'bi bi-copy';
            icon.setAttribute('aria-hidden', 'true');
            btn.appendChild(icon);
            geoPop.appendChild(btn);
        } else if (!where) {
            geoPop.textContent = 'Nothing known about this address';
        }

        document.body.appendChild(geoPop);
        var r = trigger.getBoundingClientRect();
        var left = Math.min(r.left, document.documentElement.clientWidth - geoPop.offsetWidth - 8);
        geoPop.style.left = Math.max(left + window.scrollX, 0) + 'px';
        geoPop.style.top = (r.bottom + window.scrollY + 4) + 'px';
    }

    document.addEventListener('click', function (e) {
        var trigger = e.target.closest('[data-geo]');
        if (trigger) {
            e.preventDefault();
            if (geoPop && geoPop.trigger === trigger) {
                closeGeo();
            } else {
                openGeo(trigger);
            }
            return;
        }

        // A click on the popover itself (the copy button) leaves it open.
        if (geoPop && !geoPop.contains(e.target)) {
            closeGeo();
        }
    });

    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape') {
            closeGeo();
            return;
        }
        if ((e.key === 'Enter' || e.key === ' ') && e.target.matches && e.target.matches('[data-geo]')) {
            e.preventDefault();
            e.target.click();
        }
    });

    window.addEventListener('resize', closeGeo);

    // ── Bulk select ────────────────────────────────────────────────────────────
    // A [data-bulk] scope contains .bulk-check item boxes, an optional .bulk-all toggle,
    // a .bulk-bar (revealed once something is selected) with [data-bulk-count], and
    // [data-bulk-action] forms. On every change the checked ids are mirrored into each
    // action form as hidden `ids` fields, so a plain (or data-confirm) submit just works.
    function syncBulk(scope) {
        var checks = scope.querySelectorAll('.bulk-check');
        var ids = [];
        checks.forEach(function (c) {
            if (c.checked) ids.push(c.value);
        });

        var bar = scope.querySelector('.bulk-bar');
        if (bar) bar.hidden = ids.length === 0;
        var count = scope.querySelector('[data-bulk-count]');
        if (count) count.textContent = ids.length + ' selected';
        var all = scope.querySelector('.bulk-all');
        if (all) {
            all.checked = ids.length > 0 && ids.length === checks.length;
            all.indeterminate = ids.length > 0 && ids.length < checks.length;
        }

        scope.querySelectorAll('[data-bulk-action]').forEach(function (form) {
            form.querySelectorAll('input[data-bulk-id]').forEach(function (n) {
                n.remove();
            });
            ids.forEach(function (id) {
                var i = document.createElement('input');
                i.type = 'hidden';
                i.name = 'ids';
                i.value = id;
                i.setAttribute('data-bulk-id', '');
                form.appendChild(i);
            });
        });
    }

    // A conversion picker's help (_ConversionHelp) follows whatever option it is on.
    document.addEventListener('change', function (e) {
        if (!e.target.id) return;
        var help = document.querySelector('[data-profile-help="' + e.target.id + '"]');
        if (!help) return;
        var value = e.target.value || help.getAttribute('data-profile-empty');
        help.querySelectorAll('[data-profile]').forEach(function (block) {
            block.hidden = block.getAttribute('data-profile') !== value;
        });
    });

    document.addEventListener('change', function (e) {
        var scope = e.target.closest('[data-bulk]');
        if (!scope) return;
        if (e.target.classList.contains('bulk-all')) {
            var on = e.target.checked;
            scope.querySelectorAll('.bulk-check').forEach(function (c) {
                c.checked = on;
            });
        }
        if (e.target.classList.contains('bulk-check') || e.target.classList.contains('bulk-all')) {
            syncBulk(scope);
        }
    });
})();
