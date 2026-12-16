/**
 * Enhanced Select - 将原生 select 替换为更易用的 UI
 * 规则：
 *   - 选项 <= 6 个：渲染为水平 chip 按钮组（一眼可见，点击一次选中）
 *   - 选项 > 6 个：保持可搜索下拉框（解决选项过多无法平铺的问题）
 * 自动扫描所有 .form-select 和 .form-control select，保持与 Blazor 绑定兼容
 */
(function () {
    'use strict';

    const CHIP_THRESHOLD = 6;

    /**
     * Blazor 是直接用 property 改选中项的（select.value = x），既不派发 change，
     * 也不改 value attribute——原生 select 没有任何事件能把这件事通知出去。
     * 于是数据已经换成新的，界面上还写着旧选项：点「重置」把筛选条件清空后，
     * 下拉框仍显示上一个账户，用户会以为重置没生效（2026-12-09 交易流水面板踩到）。
     * 这里给元素包一层 value setter，让程序化改值也能刷新显示。
     */
    function hookValueChange(select, onChange) {
        if (select.__bhValueHooked) return;
        const desc = Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value');
        if (!desc || !desc.set || !desc.get) return;
        select.__bhValueHooked = true;
        Object.defineProperty(select, 'value', {
            configurable: true,
            get: function () { return desc.get.call(this); },
            set: function (value) {
                desc.set.call(this, value);
                // 显示刷新失败不能影响取值本身
                try { onChange(); } catch (e) { console.error('[enhanced-select]', e); }
            }
        });
    }

    function initEnhancedSelects(root) {
        const selects = root.querySelectorAll('select.form-select, select.form-control');
        selects.forEach(enhanceSelect);
    }

    function enhanceSelect(originalSelect) {
        if (originalSelect.dataset.enhanced === 'true') return;
        if (originalSelect.closest('.enhanced-select-wrapper')) return;
        // 显式声明「保留原生 select」：选项少、需要键盘/自动化按原生语义交互时用
        // （例如账本备份的「导出范围」，4 个短选项）。只影响写了该属性的控件，
        // 其余 select 一律照旧增强。
        if (originalSelect.dataset.enhancedMode === 'native') return;

        const optionCount = originalSelect.options.length;
        // 长文本/大量选项的选择器可显式要求用下拉（data-enhanced-mode="dropdown"）
        const forceDropdown = originalSelect.dataset.enhancedMode === 'dropdown';

        const wrapper = document.createElement('div');
        wrapper.className = 'enhanced-select-wrapper';
        originalSelect.parentNode.insertBefore(wrapper, originalSelect);
        wrapper.appendChild(originalSelect);

        if (!forceDropdown && optionCount <= CHIP_THRESHOLD) {
            renderChips(wrapper, originalSelect);
        } else {
            renderDropdown(wrapper, originalSelect);
        }

        originalSelect.style.display = 'none';
        originalSelect.dataset.enhanced = 'true';
    }

    // ========== Chip 模式（选项少，平铺显示）==========
    function renderChips(wrapper, originalSelect) {
        wrapper.classList.add('enhanced-select-chips-mode');

        const chipsContainer = document.createElement('div');
        chipsContainer.className = 'enhanced-select-chips';
        wrapper.appendChild(chipsContainer);

        function buildChips() {
            // 选项是异步加载的：初始化时可能只有 1 项，之后暴增到几十项。
            // 一旦超过平铺阈值，就销毁 chip 组，改用可搜索下拉，避免撑爆页面。
            if (originalSelect.options.length > CHIP_THRESHOLD) {
                observer.disconnect();
                originalSelect.removeEventListener('change', buildChips);
                chipsContainer.remove();
                wrapper.classList.remove('enhanced-select-chips-mode');
                renderDropdown(wrapper, originalSelect);
                return;
            }

            // disabled 会随 Blazor 状态异步变化，不能只在初始化时读一次
            const disabled = originalSelect.disabled;
            chipsContainer.classList.toggle('disabled', disabled);
            chipsContainer.innerHTML = '';
            for (let i = 0; i < originalSelect.options.length; i++) {
                const opt = originalSelect.options[i];
                const chip = document.createElement('button');
                chip.type = 'button';
                chip.className = 'enhanced-select-chip' + (opt.selected ? ' selected' : '');
                chip.textContent = opt.text;
                chip.disabled = disabled;
                chip.addEventListener('click', function () {
                    if (originalSelect.disabled) return;
                    originalSelect.value = opt.value;
                    originalSelect.dispatchEvent(new Event('change', { bubbles: true }));
                    buildChips();
                });
                chipsContainer.appendChild(chip);
            }
        }

        originalSelect.addEventListener('change', buildChips);

        // 监听 value / disabled / 子节点变化（Blazor 异步加载选项并解除禁用）
        const observer = new MutationObserver(buildChips);
        observer.observe(originalSelect, { attributes: true, attributeFilter: ['value', 'disabled'], childList: true, subtree: true });
        hookValueChange(originalSelect, buildChips);

        buildChips();
    }

    // ========== 下拉框模式（选项多，可搜索）==========
    function renderDropdown(wrapper, originalSelect) {
        wrapper.classList.add('enhanced-select-dropdown-mode');

        const trigger = document.createElement('div');
        trigger.className = 'enhanced-select-trigger';
        wrapper.appendChild(trigger);

        const dropdown = document.createElement('div');
        dropdown.className = 'enhanced-select-dropdown';
        wrapper.appendChild(dropdown);

        const searchBox = document.createElement('input');
        searchBox.type = 'text';
        searchBox.className = 'enhanced-select-search';
        searchBox.placeholder = '搜索...';
        dropdown.appendChild(searchBox);

        const optionsContainer = document.createElement('div');
        optionsContainer.className = 'enhanced-select-options';
        dropdown.appendChild(optionsContainer);

        let isOpen = false;

        function updateTrigger() {
            const selected = originalSelect.options[originalSelect.selectedIndex];
            trigger.textContent = selected ? selected.text : '请选择...';
        }

        function buildOptions(filter) {
            optionsContainer.innerHTML = '';
            const filterLower = (filter || '').toLowerCase();
            let hasMatch = false;

            for (let i = 0; i < originalSelect.options.length; i++) {
                const opt = originalSelect.options[i];
                const text = opt.text;
                if (filterLower && !text.toLowerCase().includes(filterLower)) continue;

                hasMatch = true;
                const item = document.createElement('div');
                item.className = 'enhanced-select-option' + (opt.selected ? ' selected' : '');
                item.textContent = text;
                item.dataset.value = opt.value;
                item.addEventListener('click', function (e) {
                    e.stopPropagation();
                    originalSelect.value = opt.value;
                    originalSelect.dispatchEvent(new Event('change', { bubbles: true }));
                    updateTrigger();
                    closeDropdown();
                });
                optionsContainer.appendChild(item);
            }

            if (!hasMatch) {
                const empty = document.createElement('div');
                empty.className = 'enhanced-select-empty';
                empty.textContent = '无匹配选项';
                optionsContainer.appendChild(empty);
            }
        }

        function openDropdown() {
            if (isOpen || originalSelect.disabled) return;
            isOpen = true;
            wrapper.classList.add('open');
            searchBox.value = '';
            buildOptions('');
            dropdown.style.display = 'block';
            setTimeout(() => searchBox.focus(), 10);
        }

        function closeDropdown() {
            if (!isOpen) return;
            isOpen = false;
            wrapper.classList.remove('open');
            dropdown.style.display = 'none';
        }

        function syncDisabled() {
            const disabled = originalSelect.disabled;
            trigger.classList.toggle('disabled', disabled);
            searchBox.disabled = disabled;
            if (disabled) closeDropdown();
        }

        trigger.addEventListener('click', function (e) {
            e.stopPropagation();
            if (isOpen) {
                closeDropdown();
            } else {
                openDropdown();
            }
        });

        searchBox.addEventListener('input', function () {
            buildOptions(this.value);
        });

        searchBox.addEventListener('click', function (e) {
            e.stopPropagation();
        });

        searchBox.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') {
                closeDropdown();
                return;
            }
            if (e.key === 'Enter') {
                const first = optionsContainer.querySelector('.enhanced-select-option');
                if (first) first.click();
                return;
            }
        });

        // 监听 value / disabled / 子节点变化（Blazor 重新渲染 option 列表并解除禁用）
        const observer = new MutationObserver(function () {
            syncDisabled();
            updateTrigger();
            buildOptions('');
        });
        observer.observe(originalSelect, { attributes: true, attributeFilter: ['value', 'disabled'], childList: true, subtree: true });

        originalSelect.addEventListener('change', updateTrigger);
        hookValueChange(originalSelect, updateTrigger);

        document.addEventListener('click', function (e) {
            if (!wrapper.contains(e.target)) {
                closeDropdown();
            }
        });

        syncDisabled();
        updateTrigger();
        buildOptions('');
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', function () {
            initEnhancedSelects(document);
        });
    } else {
        initEnhancedSelects(document);
    }

    const bodyObserver = new MutationObserver(function (mutations) {
        mutations.forEach(function (m) {
            m.addedNodes.forEach(function (node) {
                if (node.nodeType === 1) {
                    initEnhancedSelects(node);
                }
            });
        });
    });
    bodyObserver.observe(document.body, { childList: true, subtree: true });
})();
