// The peeking cat watches the cursor, or the field being typed in.
(function () {
    var eyes = Array.prototype.slice.call(document.querySelectorAll('.cat__eye'));
    if (!eyes.length || matchMedia('(prefers-reduced-motion: reduce)').matches) return;

    function lookAt(x, y) {
        eyes.forEach(function (eye) {
            var box = eye.getBoundingClientRect();
            var dx = x - (box.left + box.width / 2), dy = y - (box.top + box.height / 2);
            var far = Math.max(1, Math.hypot(dx, dy));
            eye.style.setProperty('--x', (dx / far).toFixed(3));
            eye.style.setProperty('--y', (dy / far).toFixed(3));
        });
    }

    document.addEventListener('pointermove', function (e) {
        lookAt(e.clientX, e.clientY);
    });
    document.addEventListener('focusin', function (e) {
        var box = e.target.getBoundingClientRect();
        lookAt(box.left + box.width / 3, box.top + box.height / 2);
    });
})();
