// Admin "Server setup" upload self-test: POST increasing body sizes straight through the reverse proxy to
// prove it forwards large uploads. A too-low nginx client_max_body_size, or a WAF that buffers/blocks big
// bodies, shows up as a failed or short POST at a specific size. Uses the same XHR the real uploader does.
(function () {
    var btn = document.getElementById('selftestBtn');
    var out = document.getElementById('selftestResult');
    if (!btn || !out) return;

    var SIZES_MB = [16, 50, 100];

    btn.addEventListener('click', function () {
        btn.disabled = true;
        show('secondary', 'Testing…');
        run(0, 0);
    });

    function run(i, maxOk) {
        if (i >= SIZES_MB.length) {
            show('success', 'Everything up to ' + maxOk + ' MB gets through.');
            btn.disabled = false;
            return;
        }
        var mb = SIZES_MB[i];
        show('secondary', 'Testing ' + mb + ' MB…');
        post(mb).then(function (res) {
            if (res.ok && res.received === mb * 1024 * 1024) run(i + 1, mb);
            else fail(mb, maxOk, res, null);
        }).catch(function (e) {
            fail(mb, maxOk, null, e);
        });
    }

    function post(mb) {
        var bytes = mb * 1024 * 1024;
        var body = new Blob([new Uint8Array(bytes)]);
        return new Promise(function (resolve, reject) {
            var xhr = new XMLHttpRequest();
            xhr.open('POST', '/settings/server/selftest');
            xhr.onload = function () {
                var received = -1;
                try {
                    received = JSON.parse(xhr.responseText).received;
                } catch (e) {
                }
                resolve({ok: xhr.status >= 200 && xhr.status < 300, status: xhr.status, received: received});
            };
            xhr.onerror = function () {
                reject(new Error('network'));
            };
            xhr.send(body);
        });
    }

    function fail(mb, maxOk, res, err) {
        btn.disabled = false;
        var cause = err
            ? 'the connection dropped, probably a body size limit or a WAF'
            : (res && res.status === 413)
                ? 'it was rejected with 413 Payload Too Large'
                : 'it failed with HTTP ' + (res ? res.status : '?') + ' (' + (res ? res.received : '?') + ' of ' + (mb * 1024 * 1024) + ' bytes arrived)';
        // 16 MB is the real chunk size, so once it passes, uploads work - larger sizes are only a headroom
        // check and a failure there is informational, not a problem to fix.
        if (maxOk >= SIZES_MB[0]) {
            show('success', 'Uploads in the browser work. At ' + mb + ' MB ' + cause + '. That only matters for the API, which sends a file in one request.');
        } else {
            show('danger', 'Uploads don\'t get through. At 16 MB ' + cause + '. Check client_max_body_size and any WAF.');
        }
    }

    function show(kind, text) {
        out.className = 'alert alert-' + kind + ' py-2 small mt-2 mb-0';
        out.textContent = text;
    }
})();
