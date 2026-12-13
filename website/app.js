/* Local Media Manager — static site interactions (no dependencies). */
(function () {
  'use strict';

  var root = document.documentElement;
  var themeKey = 'lmm-site-theme';
  var prefersReducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)');
  var prefersDark = window.matchMedia('(prefers-color-scheme: dark)');

  function readStoredTheme() {
    try {
      var value = localStorage.getItem(themeKey);
      return value === 'dark' || value === 'light' ? value : null;
    } catch (error) {
      return null;
    }
  }

  function storeTheme(theme) {
    try {
      localStorage.setItem(themeKey, theme);
    } catch (error) {
      /* Storage can be unavailable when opening the file directly. */
    }
  }

  function applyTheme(theme, persist) {
    var next = theme === 'dark' ? 'dark' : 'light';
    root.dataset.theme = next;
    root.style.colorScheme = next;

    if (persist) {
      storeTheme(next);
    }

    var isDark = next === 'dark';
    document.querySelectorAll('[data-theme-toggle]').forEach(function (button) {
      button.setAttribute('aria-label', isDark ? '切换到浅色模式' : '切换到深色模式');
      button.setAttribute('title', isDark ? '切换到浅色模式' : '切换到深色模式');
      button.setAttribute('aria-pressed', isDark ? 'true' : 'false');
    });

    var meta = document.querySelector('meta[name="theme-color"]');
    if (meta) {
      meta.setAttribute('content', isDark ? '#080c16' : '#f6f8fc');
    }
  }

  applyTheme(root.dataset.theme === 'dark' ? 'dark' : 'light', false);

  document.querySelectorAll('[data-theme-toggle]').forEach(function (button) {
    button.addEventListener('click', function () {
      applyTheme(root.dataset.theme === 'dark' ? 'light' : 'dark', true);
    });
  });

  var onSystemThemeChange = function (event) {
    if (!readStoredTheme()) {
      applyTheme(event.matches ? 'dark' : 'light', false);
    }
  };
  if (typeof prefersDark.addEventListener === 'function') {
    prefersDark.addEventListener('change', onSystemThemeChange);
  } else if (typeof prefersDark.addListener === 'function') {
    prefersDark.addListener(onSystemThemeChange);
  }

  /* ------------------------------------------------------------------------
     Mobile main navigation
     ------------------------------------------------------------------------ */

  var navToggle = document.querySelector('[data-nav-toggle]');
  var siteNav = document.querySelector('[data-site-nav]');

  function setNavOpen(open) {
    if (!navToggle || !siteNav) return;
    siteNav.classList.toggle('is-open', open);
    navToggle.setAttribute('aria-expanded', open ? 'true' : 'false');
    navToggle.setAttribute('aria-label', open ? '关闭菜单' : '打开菜单');
  }

  if (navToggle && siteNav) {
    navToggle.addEventListener('click', function () {
      setNavOpen(!siteNav.classList.contains('is-open'));
    });

    siteNav.querySelectorAll('a').forEach(function (link) {
      link.addEventListener('click', function () {
        setNavOpen(false);
      });
    });

    document.addEventListener('click', function (event) {
      if (!siteNav.classList.contains('is-open')) return;
      if (siteNav.contains(event.target) || navToggle.contains(event.target)) return;
      setNavOpen(false);
    });
  }

  /* ------------------------------------------------------------------------
     Reveal-on-scroll (progressive enhancement)
     ------------------------------------------------------------------------ */

  var revealElements = Array.prototype.slice.call(document.querySelectorAll('.reveal'));
  if (revealElements.length && 'IntersectionObserver' in window && !prefersReducedMotion.matches) {
    revealElements.forEach(function (element) {
      element.classList.add('reveal-pending');
    });

    var revealObserver = new IntersectionObserver(function (entries) {
      entries.forEach(function (entry) {
        if (!entry.isIntersecting) return;
        entry.target.classList.remove('reveal-pending');
        entry.target.classList.add('reveal-visible');
        revealObserver.unobserve(entry.target);
      });
    }, { threshold: 0.1, rootMargin: '0px 0px -36px 0px' });

    revealElements.forEach(function (element) {
      revealObserver.observe(element);
    });
  }

  /* ------------------------------------------------------------------------
     Copy buttons
     ------------------------------------------------------------------------ */

  var copyStatus = document.createElement('span');
  copyStatus.setAttribute('aria-live', 'polite');
  copyStatus.style.cssText = 'position:absolute;width:1px;height:1px;padding:0;margin:-1px;overflow:hidden;clip:rect(0,0,0,0);white-space:nowrap;border:0;';
  document.body.appendChild(copyStatus);

  function fallbackCopy(text) {
    var textarea = document.createElement('textarea');
    textarea.value = text;
    textarea.setAttribute('readonly', '');
    textarea.style.cssText = 'position:fixed;top:-9999px;left:-9999px;opacity:0;';
    document.body.appendChild(textarea);
    textarea.focus();
    textarea.select();

    var succeeded = false;
    try {
      succeeded = document.execCommand('copy');
    } catch (error) {
      succeeded = false;
    }
    textarea.remove();
    return succeeded;
  }

  function copyText(text) {
    if (navigator.clipboard && window.isSecureContext) {
      return navigator.clipboard.writeText(text).then(function () {
        return true;
      }).catch(function () {
        return fallbackCopy(text);
      });
    }
    return Promise.resolve(fallbackCopy(text));
  }

  document.querySelectorAll('.copy-btn[data-copy]').forEach(function (button) {
    button.addEventListener('click', function () {
      var target = document.querySelector(button.getAttribute('data-copy'));
      if (!target) return;

      var text = target.innerText.replace(/\r\n/g, '\n').replace(/\n+$/, '') + '\n';
      var label = button.querySelector('span');
      var originalLabel = label ? label.textContent : '复制';
      var originalTitle = button.getAttribute('title') || '';

      copyText(text).then(function (succeeded) {
        button.classList.toggle('is-copied', succeeded);
        if (label) label.textContent = succeeded ? '已复制' : '复制失败';
        button.setAttribute('title', succeeded ? '已复制到剪贴板' : '复制失败，请手动选择');
        copyStatus.textContent = succeeded ? '内容已复制到剪贴板' : '复制失败，请手动选择文本';

        window.setTimeout(function () {
          button.classList.remove('is-copied');
          if (label) label.textContent = originalLabel;
          button.setAttribute('title', originalTitle);
          copyStatus.textContent = '';
        }, 1800);
      });
    });
  });

  /* ------------------------------------------------------------------------
     Accordion (FAQ)
     ------------------------------------------------------------------------ */

  document.querySelectorAll('[data-accordion]').forEach(function (accordion) {
    var triggers = Array.prototype.slice.call(accordion.querySelectorAll('.accordion-trigger'));

    function setOpen(trigger, open) {
      var panel = document.getElementById(trigger.getAttribute('aria-controls'));
      var item = trigger.closest('.accordion-item');
      trigger.setAttribute('aria-expanded', open ? 'true' : 'false');
      if (item) item.classList.toggle('is-open', open);
      if (panel) panel.hidden = !open;
    }

    triggers.forEach(function (trigger, index) {
      trigger.addEventListener('click', function () {
        var isOpen = trigger.getAttribute('aria-expanded') === 'true';
        if (!isOpen) {
          triggers.forEach(function (other) {
            if (other !== trigger) setOpen(other, false);
          });
        }
        setOpen(trigger, !isOpen);
      });

      trigger.addEventListener('keydown', function (event) {
        if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp' && event.key !== 'Home' && event.key !== 'End') {
          return;
        }
        event.preventDefault();
        var next = index;
        if (event.key === 'ArrowDown') next = (index + 1) % triggers.length;
        if (event.key === 'ArrowUp') next = (index - 1 + triggers.length) % triggers.length;
        if (event.key === 'Home') next = 0;
        if (event.key === 'End') next = triggers.length - 1;
        triggers[next].focus();
      });
    });
  });

  /* ------------------------------------------------------------------------
     Tabs (install methods)
     ------------------------------------------------------------------------ */

  var tabComponents = [];

  document.querySelectorAll('[data-tabs]').forEach(function (component) {
    var tabButtons = Array.prototype.slice.call(component.querySelectorAll('[role="tab"]'));
    var panels = tabButtons.map(function (tab) {
      return document.getElementById(tab.getAttribute('aria-controls'));
    });

    function activate(index, moveFocus) {
      tabButtons.forEach(function (tab, tabIndex) {
        var selected = tabIndex === index;
        tab.setAttribute('aria-selected', selected ? 'true' : 'false');
        tab.setAttribute('tabindex', selected ? '0' : '-1');
        tab.classList.toggle('is-active', selected);
      });

      panels.forEach(function (panel, panelIndex) {
        if (!panel) return;
        if (panelIndex === index) {
          panel.hidden = false;
        } else {
          panel.hidden = true;
        }
      });

      if (moveFocus && tabButtons[index]) {
        tabButtons[index].focus();
      }

      window.setTimeout(function () {
        window.dispatchEvent(new Event('scroll'));
      }, 0);
    }

    tabButtons.forEach(function (tab, index) {
      tab.addEventListener('click', function () {
        activate(index, false);
      });

      tab.addEventListener('keydown', function (event) {
        var next = index;
        if (event.key === 'ArrowRight') next = (index + 1) % tabButtons.length;
        else if (event.key === 'ArrowLeft') next = (index - 1 + tabButtons.length) % tabButtons.length;
        else if (event.key === 'Home') next = 0;
        else if (event.key === 'End') next = tabButtons.length - 1;
        else return;

        event.preventDefault();
        activate(next, true);
      });
    });

    var initialIndex = tabButtons.findIndex(function (tab) {
      return tab.getAttribute('aria-selected') === 'true';
    });
    activate(initialIndex < 0 ? 0 : initialIndex, false);

    function syncTabWithHash() {
      if (!window.location.hash || window.location.hash.length < 2) return;
      var id;
      try {
        id = decodeURIComponent(window.location.hash.slice(1));
      } catch (error) {
        return;
      }
      var target = document.getElementById(id);
      if (!target) return;
      var panel = target.closest('.tab-panel');
      if (!panel) return;

      var panelIndex = panels.indexOf(panel);
      if (panelIndex < 0 || !panel.hidden) return;

      activate(panelIndex, false);
      window.setTimeout(function () {
        target.scrollIntoView({ block: 'start', behavior: prefersReducedMotion.matches ? 'auto' : 'smooth' });
      }, 30);
    }

    tabComponents.push({ sync: syncTabWithHash });
  });

  function syncAllTabs() {
    tabComponents.forEach(function (component) {
      component.sync();
    });
  }

  window.addEventListener('hashchange', syncAllTabs);
  if (window.location.hash) {
    window.setTimeout(syncAllTabs, 0);
  }

  /* ------------------------------------------------------------------------
     Quick selection cards
     ------------------------------------------------------------------------ */

  var choiceButtons = Array.prototype.slice.call(document.querySelectorAll('[data-choice]'));
  var choiceResult = document.getElementById('choiceResult');

  choiceButtons.forEach(function (button) {
    button.addEventListener('click', function () {
      choiceButtons.forEach(function (other) {
        var selected = other === button;
        other.classList.toggle('is-selected', selected);
        other.setAttribute('aria-pressed', selected ? 'true' : 'false');
      });

      var template = document.getElementById('choice-' + button.getAttribute('data-choice'));
      if (!template || !choiceResult) return;

      choiceResult.classList.remove('is-empty');
      while (choiceResult.firstChild) {
        choiceResult.removeChild(choiceResult.firstChild);
      }
      choiceResult.appendChild(template.content.cloneNode(true));
      choiceResult.scrollIntoView({
        behavior: prefersReducedMotion.matches ? 'auto' : 'smooth',
        block: 'nearest'
      });
    });
  });

  /* ------------------------------------------------------------------------
     Guide sidebar TOC: filter, mobile drawer, scroll-spy
     ------------------------------------------------------------------------ */

  var tocFilter = document.getElementById('tocFilter');
  var tocLinks = Array.prototype.slice.call(document.querySelectorAll('[data-toc-link]'));
  var tocGroups = Array.prototype.slice.call(document.querySelectorAll('[data-toc-group]'));
  var tocClear = document.querySelector('[data-toc-clear]');
  var tocEmpty = document.getElementById('tocEmpty');
  var tocSidebar = document.getElementById('guideToc');
  var tocToggle = document.querySelector('[data-toc-toggle]');
  var tocClose = document.querySelector('[data-toc-close]');
  var tocOverlay = document.querySelector('[data-toc-overlay]');
  var tocFocusTimer = null;

  function normalizeText(value) {
    return (value || '').toLowerCase().replace(/\s+/g, ' ').trim();
  }

  function filterToc() {
    if (!tocFilter) return;
    var query = normalizeText(tocFilter.value);
    var visibleCount = 0;

    tocLinks.forEach(function (link) {
      var haystack = normalizeText(link.textContent + ' ' + (link.getAttribute('data-keywords') || ''));
      var visible = !query || haystack.indexOf(query) !== -1;
      link.hidden = !visible;
      if (visible) visibleCount += 1;
    });

    tocGroups.forEach(function (group) {
      var groupLinks = Array.prototype.slice.call(group.querySelectorAll('[data-toc-link]'));
      group.hidden = !groupLinks.some(function (link) {
        return !link.hidden;
      });
    });

    document.querySelectorAll('.toc-sub').forEach(function (sub) {
      var subLinks = Array.prototype.slice.call(sub.querySelectorAll('[data-toc-link]'));
      sub.hidden = !subLinks.some(function (link) {
        return !link.hidden;
      });
    });

    if (tocEmpty) tocEmpty.hidden = visibleCount !== 0;
    if (tocClear) tocClear.hidden = query.length === 0;
  }

  if (tocFilter) {
    tocFilter.addEventListener('input', filterToc);

    tocFilter.addEventListener('keydown', function (event) {
      if (event.key === 'Escape') {
        if (tocFilter.value) {
          tocFilter.value = '';
          filterToc();
        } else {
          tocFilter.blur();
        }
      }
    });

    document.addEventListener('keydown', function (event) {
      if (event.key !== '/' || event.ctrlKey || event.metaKey || event.altKey) return;
      var target = event.target;
      var tagName = target && target.tagName ? target.tagName.toLowerCase() : '';
      if (tagName === 'input' || tagName === 'textarea' || tagName === 'select' || (target && target.isContentEditable)) {
        return;
      }
      event.preventDefault();
      if (window.innerWidth <= 1100) {
        setTocOpen(true, true);
      }
      tocFilter.focus();
      tocFilter.select();
    });
  }

  if (tocClear && tocFilter) {
    tocClear.addEventListener('click', function () {
      tocFilter.value = '';
      filterToc();
      tocFilter.focus();
    });
  }

  function setTocOpen(open, focusFilter) {
    if (!tocSidebar) return;
    tocSidebar.classList.toggle('is-open', open);
    if (tocOverlay) tocOverlay.classList.toggle('is-visible', open);
    document.body.classList.toggle('toc-open', open);
    if (tocToggle) tocToggle.setAttribute('aria-expanded', open ? 'true' : 'false');

    if (tocFocusTimer) {
      window.clearTimeout(tocFocusTimer);
      tocFocusTimer = null;
    }

    if (open) {
      setNavOpen(false);
      tocFocusTimer = window.setTimeout(function () {
        var focusTarget = focusFilter ? tocFilter : (tocClose || tocFilter);
        if (focusTarget) focusTarget.focus();
        tocFocusTimer = null;
      }, 240);
    }
  }

  if (tocToggle && tocSidebar) {
    tocToggle.addEventListener('click', function () {
      setTocOpen(!tocSidebar.classList.contains('is-open'));
    });
  }

  if (tocClose) {
    tocClose.addEventListener('click', function () {
      setTocOpen(false);
      if (tocToggle) tocToggle.focus();
    });
  }

  if (tocOverlay) {
    tocOverlay.addEventListener('click', function () {
      setTocOpen(false);
    });
  }

  if (tocSidebar) {
    tocSidebar.querySelectorAll('a[href^="#"]').forEach(function (link) {
      link.addEventListener('click', function () {
        if (window.innerWidth <= 1100) {
          setTocOpen(false);
        }
      });
    });
  }

  document.addEventListener('keydown', function (event) {
    if (event.key !== 'Escape') return;
    setNavOpen(false);
    if (tocSidebar && tocSidebar.classList.contains('is-open')) {
      setTocOpen(false);
      if (tocToggle) tocToggle.focus();
    }
  });

  window.addEventListener('resize', function () {
    if (window.innerWidth > 1100 && tocSidebar && tocSidebar.classList.contains('is-open')) {
      setTocOpen(false);
    }
    if (window.innerWidth > 980) {
      setNavOpen(false);
    }
  });

  var spyLinks = tocLinks.filter(function (link) {
    return link.hash && link.hash.length > 1;
  });
  var spySections = Array.prototype.slice.call(document.querySelectorAll('[data-spy]'));
  var progressBar = document.querySelector('[data-reading-progress]');
  var backToTopButtons = Array.prototype.slice.call(document.querySelectorAll('[data-back-to-top]'));
  var scrollTicking = false;
  var lastSpyId = null;

  function updateScrollState() {
    var header = document.querySelector('.site-header');
    var offset = (header ? header.offsetHeight : 0) + 28;
    var scrollY = window.scrollY || window.pageYOffset;
    var threshold = scrollY + offset;
    var currentId = null;
    var visibleSections = [];

    spySections.forEach(function (section) {
      if (!section.id) return;
      if (section.closest('[hidden]') || section.offsetParent === null) return;
      visibleSections.push(section);
      var sectionTop = section.getBoundingClientRect().top + scrollY;
      if (sectionTop <= threshold) {
        currentId = section.id;
      }
    });

    var atBottom = window.innerHeight + scrollY >= document.documentElement.scrollHeight - 8;
    if (atBottom && visibleSections.length) {
      currentId = visibleSections[visibleSections.length - 1].id;
    } else if (!currentId && visibleSections.length) {
      currentId = visibleSections[0].id;
    }

    var activeLink = null;

    if (spyLinks.length) {
      spyLinks.forEach(function (link) {
        var active = currentId !== null && link.hash === '#' + currentId;
        link.classList.toggle('is-active', active);
        if (active) {
          activeLink = link;
          link.setAttribute('aria-current', 'location');
        } else {
          link.removeAttribute('aria-current');
        }
      });
    }

    if (activeLink && activeLink.offsetParent !== null && tocSidebar && window.innerWidth > 1100 && currentId !== lastSpyId) {
      var sidebarRect = tocSidebar.getBoundingClientRect();
      var linkRect = activeLink.getBoundingClientRect();
      if (linkRect.top < sidebarRect.top + 42) {
        tocSidebar.scrollTop -= sidebarRect.top + 42 - linkRect.top;
      } else if (linkRect.bottom > sidebarRect.bottom - 16) {
        tocSidebar.scrollTop += linkRect.bottom - sidebarRect.bottom + 16;
      }
    }
    lastSpyId = currentId;

    if (progressBar) {
      var scrollable = document.documentElement.scrollHeight - window.innerHeight;
      var progress = scrollable > 0 ? Math.min(100, Math.max(0, (scrollY / scrollable) * 100)) : 0;
      progressBar.style.width = progress + '%';
    }

    backToTopButtons.forEach(function (button) {
      button.classList.toggle('is-visible', scrollY > 620);
    });
  }

  function requestScrollUpdate() {
    if (scrollTicking) return;
    scrollTicking = true;
    window.requestAnimationFrame(function () {
      updateScrollState();
      scrollTicking = false;
    });
  }

  window.addEventListener('scroll', requestScrollUpdate, { passive: true });
  window.addEventListener('resize', requestScrollUpdate);
  updateScrollState();

  backToTopButtons.forEach(function (button) {
    button.addEventListener('click', function () {
      window.scrollTo({
        top: 0,
        behavior: prefersReducedMotion.matches ? 'auto' : 'smooth'
      });
    });
  });

  document.querySelectorAll('.guide-footer a[href="#guideMain"]').forEach(function (link) {
    link.addEventListener('click', function (event) {
      event.preventDefault();
      window.scrollTo({ top: 0, behavior: prefersReducedMotion.matches ? 'auto' : 'smooth' });
    });
  });

  /* ------------------------------------------------------------------------
     Screenshot Lightbox (zero-dependency click-to-zoom for manual figures)
     ------------------------------------------------------------------------ */

  var zoomTriggers = Array.prototype.slice.call(document.querySelectorAll('[data-lightbox]'));
  if (zoomTriggers.length) {
    var lightbox = document.createElement('div');
    lightbox.className = 'lmm-lightbox';
    lightbox.setAttribute('role', 'dialog');
    lightbox.setAttribute('aria-modal', 'true');
    lightbox.setAttribute('aria-label', '查看大图');
    lightbox.innerHTML =
      '<button type="button" class="lmm-lightbox-close" aria-label="关闭大图">×</button>' +
      '<div class="lmm-lightbox-stage"><img src="" alt=""></div>' +
      '<p class="lmm-lightbox-caption"></p>';
    document.body.appendChild(lightbox);

    var lbImg = lightbox.querySelector('img');
    var lbCaption = lightbox.querySelector('.lmm-lightbox-caption');
    var lbClose = lightbox.querySelector('.lmm-lightbox-close');
    var lastFocused = null;

    function closeLightbox() {
      lightbox.classList.remove('is-open');
      document.body.style.overflow = '';
      if (lastFocused && typeof lastFocused.focus === 'function') {
        lastFocused.focus();
      }
    }

    function openLightbox(src, alt, caption) {
      lastFocused = document.activeElement;
      lbImg.src = src;
      lbImg.alt = alt || '';
      lbCaption.textContent = caption || alt || '';
      lbCaption.hidden = !lbCaption.textContent;
      lightbox.classList.add('is-open');
      document.body.style.overflow = 'hidden';
      lbClose.focus();
    }

    zoomTriggers.forEach(function (trigger) {
      trigger.addEventListener('click', function () {
        var img = trigger.tagName === 'IMG' ? trigger : trigger.querySelector('img');
        if (!img) return;
        var figure = trigger.closest('figure');
        var figcaption = figure ? figure.querySelector('figcaption') : null;
        var caption = trigger.getAttribute('data-caption') || (figcaption ? figcaption.textContent.trim() : img.alt);
        openLightbox(img.currentSrc || img.src, img.alt, caption);
      });
    });

    lbClose.addEventListener('click', closeLightbox);
    lightbox.addEventListener('click', function (event) {
      if (event.target === lightbox) closeLightbox();
    });
    document.addEventListener('keydown', function (event) {
      if (event.key === 'Escape' && lightbox.classList.contains('is-open')) {
        closeLightbox();
      }
    });
  }
}());
