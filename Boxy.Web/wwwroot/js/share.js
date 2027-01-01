// The share page: playback recovery and the like button.
(function () {
    // Two different failures, which must not be treated the same way.
    //
    // A DEAD CONNECTION. iOS gives up for good when a range request dies mid-stream (a scrub burst
    // tripping the proxy, a Wi-Fi/cellular hand-off): the element lands in a fatal error or an endless
    // stall and the native controls never retry. Desktop browsers reconnect on their own. So remember
    // the position, reload, seek back and resume - capped, so a genuinely dead link still surfaces the
    // browser's error UI instead of looping.
    //
    // A MISSING DECODER. The player is offered the H.265 rendition first and the H.264 one behind it,
    // and a browser that knows it can't decode H.265 skips that source by itself - no JS needed. But a
    // browser that ACCEPTS the source and then fails to decode it is a dead end: per the HTML spec,
    // once decoding has begun a decode error aborts resource selection outright, so it will NOT fall
    // through to the next <source> on its own. Nobody rescues that but us.
    //
    // Reloading an undecodable file, which is what this used to do to every error, fixes neither.
    var media = document.querySelector('video.share-video, .share-file audio');
    if (!media) return;

    var fallback = media.getAttribute('data-fallback');
    var swapped = false;
    var everPlayed = false;
    var attempts = 0;
    var lastTime = 0;
    var stuckMs = 0;

    // Whether a single frame has ever made it to the screen. This is what tells the two failures
    // apart: a decoder that has been running cannot suddenly be missing.
    media.addEventListener('timeupdate', function () {
        if (media.currentTime > 0) everPlayed = true;
    });

    // What the viewer asked for. The element can't be asked after a failure: Safari has already put itself
    // on pause by then, without a pause event.
    var wantsPlay = false;
    media.addEventListener('play', function () { wantsPlay = true; });
    media.addEventListener('pause', function () { wantsPlay = false; });

    // Reload whatever the element is pointing at, keeping the viewer's place.
    function reload() {
        var at = media.currentTime;
        var resume = wantsPlay && !media.ended;
        var scrubbed = false;
        function noteScrub() { scrubbed = true; }
        media.load();
        media.addEventListener('seeking', noteScrub);
        media.addEventListener('loadedmetadata', function seekBack() {
            media.removeEventListener('loadedmetadata', seekBack);
            media.removeEventListener('seeking', noteScrub);
            // Only restore the remembered spot if the viewer didn't scrub while the reload was in
            // flight. Metadata can take seconds on a slow link, and warping them forward to a stale
            // position they had already left is exactly the "it suddenly jumps way ahead" bug.
            if (at > 0 && !scrubbed) media.currentTime = at;
            if (resume) {
                var p = media.play();
                if (p && p.catch) p.catch(function () {});
            }
        });
    }

    function recover() {
        if (attempts >= 3) return;
        attempts++;
        // Gentlest unwedge first: a hair's-width seek makes the pipeline re-evaluate its buffers
        // without throwing them away (what hls.js does for a stalled buffer). The full reload is the
        // sledgehammer for whatever survives it - and any real progress resets the escalation.
        if (attempts === 1 && media.currentTime > 0) {
            media.currentTime = media.currentTime + 0.1;
            return;
        }

        reload();
    }

    // Drop to the source that always plays. Setting src wins over the <source> children, so this
    // pins the element to the H.264 file and there is nothing left to fall through to.
    function useFallback() {
        swapped = true;
        media.src = fallback;
        reload();
    }

    function showNoCodec() {
        var panel = document.getElementById('noCodec');
        if (!panel) return;
        media.classList.add('d-none');
        panel.classList.remove('d-none');
        document.querySelector('.share-stage').classList.add('d-none');
    }

    media.addEventListener('error', function () {
        var code = media.error ? media.error.code : 0;

        // 4 = MEDIA_ERR_SRC_NOT_SUPPORTED: no source could be used at all. Always a codec problem.
        // 3 = MEDIA_ERR_DECODE, but ONLY when nothing ever played. The same code is also raised by a
        // corrupt range read part-way through a stream that had been decoding perfectly well - the iOS
        // scrub-death case - and a decoder that has been running is plainly not a decoder that is
        // missing. Treating that as "no codec" would hide the player on a video the viewer was
        // watching, so it goes to the reload path with every other mid-stream failure.
        var missingCodec = code === 4 || (code === 3 && !everPlayed);
        if (missingCodec) {
            if (fallback && !swapped && media.currentSrc !== fallback) {
                useFallback();
            } else {
                // Already on the file that plays everywhere and it still won't decode: a "don't convert
                // it" upload in a codec this browser doesn't have. Say so, rather than leaving a black
                // rectangle with no explanation.
                showNoCodec();
            }

            return;
        }

        recover();
    });

    // A load that dies before the metadata arrives fails the <source> it was trying, not the video.
    // Once the last one has failed the element is left without a source: no error event up here, and
    // nothing for the watchdog below to see because nothing is playing. Play then stays dead until
    // the page is refreshed, over what may have been a network hiccup while the page opened (the
    // metadata is fetched right then). So run the list again a few times, spaced out, before
    // concluding that this browser really can't play any of them.
    var lastSource = media.querySelector('source:last-of-type');
    var sourceRetries = 0;
    if (lastSource) {
        lastSource.addEventListener('error', function () {
            if (sourceRetries >= 3) {
                showNoCodec();
                return;
            }

            sourceRetries++;
            setTimeout(function () {
                // 3 = NETWORK_NO_SOURCE. Anything else means another recovery already got it going.
                if (media.networkState === 3) reload();
            }, sourceRetries * 2000);
        });
        media.addEventListener('loadedmetadata', function () {
            sourceRetries = 0;
        });
    }

    // The silent failure mode: no error event, the pipeline just stops making progress. It matters
    // most on Safari, which often fires NO error for a dead HLS segment or a killed range request -
    // playback just stops. But "no progress" alone is not death: on a slow connection the clock
    // legitimately stands still while the buffer fills. So the watchdog only counts a stretch as
    // stuck when the BUFFER has stopped moving too; download activity of any kind resets it. A seek
    // still gets extra rope on top: reloading mid-seek restarts the whole wait on the same slow link.
    var lastBufEnd = -1;
    setInterval(function () {
        var bufEnd = 0;
        try {
            for (var i = 0; i < media.buffered.length; i++) bufEnd = Math.max(bufEnd, media.buffered.end(i));
        } catch (e) {
        }

        if (media.paused || media.ended) {
            stuckMs = 0;
        } else if (media.currentTime !== lastTime) {
            stuckMs = 0;
            attempts = 0; // real progress again: future hiccups may recover anew
        } else if (media.readyState < 3 && bufEnd === lastBufEnd) { // starved AND nothing arriving
            stuckMs += 3000;
            if (stuckMs >= (media.seeking ? 45000 : 15000)) {
                stuckMs = 0;
                recover();
            }
        } else {
            stuckMs = 0; // idle-but-downloading, or briefly below HAVE_FUTURE_DATA: not dead
        }

        lastTime = media.currentTime;
        lastBufEnd = bufEnd;
    }, 3000);
})();

(function () {
    var likeBtn = document.getElementById('likeBtn');
    if (!likeBtn) return;
    likeBtn.addEventListener('click', function () {
        likeBtn.disabled = true;
        fetch('/api/media/' + likeBtn.getAttribute('data-slug') + '/like', {method: 'POST'})
            .then(function (r) {
                return r.ok ? r.json() : null;
            })
            .then(function (d) {
                if (d) {
                    document.getElementById('likeCount').textContent = d.likes;
                    likeBtn.classList.toggle('is-liked', d.liked);
                    likeBtn.setAttribute('aria-pressed', d.liked);
                }
            })
            .catch(function () {
            })
            .then(function () {
                likeBtn.disabled = false;
            });
    });
})();
