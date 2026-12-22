/*
    While somebody types, the bottom menu steps aside.

    The window gives way to the keyboard (MainPage.xaml, SafeAreaEdges), so the page is shorter and what stands at its foot
    comes up: the box being typed in, which is the point, and the menu with its big round button, which is not. On a P30 the
    two of them together left about three lines of the conversation. app.css puts the menu away for as long as <html> says
    data-keyboard.

    BY THE HEIGHT AND THE FOCUS TOGETHER. A box keeps the focus when the keyboard is closed, and the menu would have stayed
    away with it; and a window can be short for another reason - two apps sharing the screen - with nothing being typed.

    THE APP'S PAGE ONLY. In a browser on a desk the window is as tall as somebody drags it.

    A CHANGE OF FOCUS NEVER BRINGS THE MENU BACK (2026-12-18). Pressing Send while typing gives the focus to Send as the finger
    goes down, and the menu came back at that moment, under the finger: the box and Send were pushed up before the finger
    lifted, the press landed on nothing, and on both phones Send closed the keyboard and sent nothing. Only the buttons at the
    foot of a page moved, which is why Next and "Aim my CV" went on working. The menu comes back when the keyboard has gone -
    the window grows - or, when the window stays short for another reason, a moment after the focus left the box.
*/
(function () {
    var KEYBOARD = 150;                 // no keyboard is lower than this, and no other bar is as high
    var SETTLED = 600;                  // ms: a keyboard has gone by then, and a press has long been delivered
    var width = 0, tallest = 0;

    function typing() {
        var at = document.activeElement;
        return !!at && at.matches('textarea, input:not([type=checkbox]):not([type=radio]):not([type=file]):not([type=range])');
    }

    // byFocus: a box or a button has just taken the focus. That may put the menu away, never bring it back.
    function look(byFocus) {
        if (window.innerWidth !== width) { width = window.innerWidth; tallest = 0; }       // turned on its side, or unfolded
        tallest = Math.max(tallest, window.innerHeight);
        var on = typing() && window.innerHeight < tallest - KEYBOARD;
        if (on || byFocus !== true) document.documentElement.toggleAttribute('data-keyboard', on);
    }

    window.addEventListener('resize', function () { look(false); });
    document.addEventListener('focusin', function () { look(true); });
    document.addEventListener('focusout', function () { setTimeout(function () { look(false); }, SETTLED); });
    look(false);
})();
