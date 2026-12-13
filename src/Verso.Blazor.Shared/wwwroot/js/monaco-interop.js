// Monaco Editor JS interop for Verso.Blazor
window.versoMonaco = (function () {
    const editors = {};
    const diffEditors = {};         // elementId → { editor, originalModel, modifiedModel }
    const layoutFns = {};           // elementId → height/layout updater
    const visibilityObservers = {}; // elementId → ResizeObserver watching for first visibility
    const dotnetRefs = {};          // model URI → DotNetObjectReference
    const registeredLanguages = new Set();
    let monacoReady = false;
    let readyCallbacks = [];
    let onReadyCallbacks = [];
    let _currentTheme = 'vs';

    // Editor font settings — overridden by VS Code extension when running in a webview
    let _editorSettings = {
        fontSize: 14,
        fontFamily: "'Cascadia Code', 'Fira Code', Consolas, monospace",
        fontLigatures: true,
        // Tallest a cell editor grows, in lines, before it scrolls inside itself; 0 means no
        // limit. A cell grows to fit its content up to here. Kept short by default so a notebook
        // stays easy to scan and a dragged cell has little distance to cover; a cell that
        // reaches it says so and points at where to raise it.
        maxLines: 30
    };

    const minEditorLines = 3;

    // The compare view is opened on purpose to read a change, so it keeps a fixed, taller limit
    // of its own rather than following the cell setting.
    const diffMaxLines = 40;

    // Height for an editor whose rendered content is contentHeight pixels tall: at least three
    // lines so an empty cell is still a comfortable target, at most maxLines lines when that is
    // above 0, plus allowance, room the limit should not count such as a horizontal scrollbar.
    // contentHeight is Monaco's own measure, which counts wrapped lines, view zones such as the
    // deleted lines an inline diff shows, and the horizontal scrollbar, none of which a line
    // count sees.
    function editorHeight(contentHeight, lineHeight, padding, maxLines, allowance) {
        let height = Math.max(contentHeight, minEditorLines * lineHeight);
        if (maxLines > 0) height = Math.min(height, maxLines * lineHeight + (allowance || 0));
        return height + padding;
    }

    function cellMaxLines() {
        const maxLines = Number(_editorSettings.maxLines);
        return maxLines > 0 ? Math.floor(maxLines) : 0;
    }

    // Apply VS Code editor settings if injected by the extension host
    if (window.__versoEditorSettings) {
        Object.assign(_editorSettings, window.__versoEditorSettings);
    }

    const completionKindMap = {
        'Method':    1,  // monaco.languages.CompletionItemKind.Method
        'Function':  1,
        'Property':  9,  // Property
        'Field':     4,  // Field
        'Variable':  5,  // Variable
        'Class':     6,  // Class
        'Interface': 7,  // Interface
        'Module':    8,  // Module
        'Keyword':  17,  // Keyword
        'Snippet':  27,  // Snippet
        'Text':     18,  // Text
        'Value':    12,  // Value
        'Enum':     15,  // Enum
        'EnumMember':16, // EnumMember
        'Struct':    6,  // Class (no distinct struct kind)
        'Event':    10,  // Event
        'Operator': 11,  // Operator
        'Unit':     13,  // Unit
    };

    function registerProviders(language) {
        if (registeredLanguages.has(language)) return;
        registeredLanguages.add(language);

        monaco.languages.registerHoverProvider(language, {
            provideHover: async function (model, position) {
                const uri = model.uri.toString();
                const ref = dotnetRefs[uri];
                if (!ref) return null;
                try {
                    const code = model.getValue();
                    const offset = model.getOffsetAt(position);
                    const result = await ref.invokeMethodAsync('GetHoverInfo', code, offset);
                    if (!result || !result.content) return null;

                    const hover = {
                        contents: [{ value: result.content }]
                    };
                    if (result.range) {
                        hover.range = new monaco.Range(
                            result.range.startLine + 1,
                            result.range.startColumn + 1,
                            result.range.endLine + 1,
                            result.range.endColumn + 1
                        );
                    }
                    return hover;
                } catch (e) {
                    return null;
                }
            }
        });

        monaco.languages.registerCompletionItemProvider(language, {
            triggerCharacters: ['.'],
            provideCompletionItems: async function (model, position) {
                const uri = model.uri.toString();
                const ref = dotnetRefs[uri];
                if (!ref) return { suggestions: [] };
                try {
                    const code = model.getValue();
                    const offset = model.getOffsetAt(position);
                    const result = await ref.invokeMethodAsync('GetCompletions', code, offset);
                    if (!result || !result.items) return { suggestions: [] };

                    const word = model.getWordUntilPosition(position);
                    const range = new monaco.Range(
                        position.lineNumber,
                        word.startColumn,
                        position.lineNumber,
                        word.endColumn
                    );

                    const suggestions = result.items.map(function (item) {
                        return {
                            label: item.displayText,
                            kind: completionKindMap[item.kind] || 18,
                            insertText: item.insertText,
                            detail: item.description || '',
                            sortText: item.sortText || item.displayText,
                            range: range
                        };
                    });
                    return { suggestions: suggestions };
                } catch (e) {
                    return { suggestions: [] };
                }
            }
        });

        monaco.languages.registerDocumentSemanticTokensProvider(language, semanticTokensProvider());
    }

    // ── Kernel diagnostics ──────────────────────────────────────────────
    // Hover and completion are pulled by Monaco; diagnostics are pushed. Each editor asks its
    // kernel for diagnostics when the user pauses typing, when the editor gains focus, and when
    // .NET asks (after the cell runs), then replaces its markers under one owner. Requests are
    // held while a cell is running, one is in flight per editor at a time, and a reply computed
    // for text the user has since changed is dropped. A focus refresh is skipped when neither the
    // text nor the kernel state has changed since the last answer, since for C# and F# a request
    // is a full compilation, and in VS Code it would queue ahead of a run that follows.
    const DIAGNOSTICS_OWNER = 'verso-kernel';
    const DIAGNOSTICS_DELAY_MS = 500;
    const DIAGNOSTICS_MAX_LINES = 2000;
    // elementId → { timer, inFlight, pending, suspended, generation, staleEpoch, answeredVersion,
    //               answeredEpoch, applyingValue }
    const diagnosticsState = {};
    const markerSeverity = { Error: 8, Warning: 4, Info: 2 }; // monaco.MarkerSeverity; Hidden is never shown

    function diagnosticsStateFor(elementId) {
        let state = diagnosticsState[elementId];
        if (!state) {
            state = {
                timer: null, inFlight: false, pending: false, suspended: false, generation: 0,
                // staleEpoch moves whenever kernel state may have changed under the text (a run
                // ended, a restart, a language change). The last answer records the model version
                // and epoch it was computed for; while both still match, a focus refresh is moot.
                staleEpoch: 0, answeredVersion: null, answeredEpoch: -1,
                applyingValue: false
            };
            diagnosticsState[elementId] = state;
        }
        return state;
    }

    // Kernel positions are 0-based and cell-relative; Monaco's are 1-based. Every coordinate is
    // clamped to the model so a stale or malformed reply cannot throw inside Monaco. An empty span
    // that starts at column 0 is a cell-level or line-level advisory and covers its whole line; an
    // empty span anywhere else is a real point (a missing ';' at the end of a line) and stays put.
    function toMarkers(model, result) {
        const lineCount = model.getLineCount();
        const markers = [];
        (result.items || []).forEach(function (item) {
            const severity = markerSeverity[item.severity];
            if (!severity) return;

            const rawStartLine = Number(item.startLine) || 0;
            const rawStartColumn = Number(item.startColumn) || 0;
            const rawEndLine = Number(item.endLine) || 0;
            const rawEndColumn = Number(item.endColumn) || 0;

            const clampLine = function (line) { return Math.min(Math.max(line, 1), lineCount); };
            const clampColumn = function (line, column) {
                return Math.min(Math.max(column, 1), model.getLineMaxColumn(line));
            };

            const startLineNumber = clampLine(rawStartLine + 1);
            let startColumn = clampColumn(startLineNumber, rawStartColumn + 1);
            let endLineNumber = clampLine(rawEndLine + 1);
            let endColumn = clampColumn(endLineNumber, rawEndColumn + 1);

            const empty = rawEndLine < rawStartLine
                || (rawEndLine === rawStartLine && rawEndColumn <= rawStartColumn);
            if (empty && rawStartColumn === 0) {
                startColumn = 1;
                endLineNumber = startLineNumber;
                endColumn = model.getLineMaxColumn(startLineNumber);
            } else if (endLineNumber < startLineNumber
                || (endLineNumber === startLineNumber && endColumn < startColumn)) {
                endLineNumber = startLineNumber;
                endColumn = startColumn;
            }

            const marker = {
                severity: severity,
                message: item.message || '',
                startLineNumber: startLineNumber,
                startColumn: startColumn,
                endLineNumber: endLineNumber,
                endColumn: endColumn
            };
            if (item.code) marker.code = item.code;
            if (result.source) marker.source = result.source;
            markers.push(marker);
        });
        return markers;
    }

    function setKernelMarkers(model, markers) {
        if (model && !model.isDisposed()) {
            monaco.editor.setModelMarkers(model, DIAGNOSTICS_OWNER, markers);
        }
    }

    function markDiagnosticsStale(state) {
        if (state) state.staleEpoch++;
    }

    // onFocus is true for a refresh triggered by the editor gaining focus, which is skipped when
    // the last answer still holds. Edits, runs and explicit requests always go through.
    // Returns a promise that settles when the request it sends does, or at once when it sends none.
    function refreshDiagnostics(elementId, onFocus) {
        const state = diagnosticsState[elementId];
        const editor = editors[elementId];
        if (!state || !editor) return Promise.resolve();

        if (onFocus && !state.pending && !state.timer) {
            const current = editor.getModel();
            if (current && current.getVersionId() === state.answeredVersion
                && state.answeredEpoch === state.staleEpoch) {
                return Promise.resolve();
            }
        }

        if (state.timer) {
            clearTimeout(state.timer);
            state.timer = null;
        }

        // A running cell holds the kernel; a request now would wait for the run and answer
        // against state it is changing. Ask once the run is over instead.
        if (state.suspended || state.inFlight) {
            state.pending = true;
            return Promise.resolve();
        }
        state.pending = false;

        const model = editor.getModel();
        if (!model) return Promise.resolve();
        const ref = dotnetRefs[model.uri.toString()];
        if (!ref) return Promise.resolve();

        // A pathological pasted cell is not analyzed at all, and what it showed before no
        // longer applies.
        if (model.getLineCount() > DIAGNOSTICS_MAX_LINES) {
            setKernelMarkers(model, []);
            return Promise.resolve();
        }

        const version = model.getVersionId();
        const generation = state.generation;
        const epoch = state.staleEpoch;
        state.inFlight = true;
        refreshSemanticTokens(model, epoch);

        return ref.invokeMethodAsync('GetDiagnostics', model.getValue())
            .then(function (result) {
                if (diagnosticsState[elementId] !== state || state.generation !== generation) return;
                if (model.isDisposed() || model.getVersionId() !== version) return;
                // Null means the request failed; a transient failure must not hide a real error.
                if (!result) return;
                setKernelMarkers(model, toMarkers(model, result));
                state.answeredVersion = version;
                state.answeredEpoch = epoch;
            })
            .catch(function () { /* failure is silence: keep what is shown */ })
            .finally(function () {
                state.inFlight = false;
                if (state.pending && !state.suspended && diagnosticsState[elementId] === state) {
                    refreshDiagnostics(elementId);
                }
            });
    }

    // ── Refresh after a run ─────────────────────────────────────────────
    // A run changes what the cells after it can refer to, so when a cell's run ends it is asked
    // again (diagnostics, and with them semantic tokens), and so is every cell below it that is
    // showing kernel markers, since those are the ones a run can visibly fix. For C# and F# each
    // request is a full compilation, so the other cells below are left to their next focus, as are
    // the cells above. The cells go top to bottom and one at a time: the cells nearest the run
    // update first, and a run started in the meantime waits behind at most one request. Nothing
    // goes while a cell runs; the walk resumes when the run is over. A cell whose answer still
    // holds for its text and kernel state is skipped.
    const refreshAfterRunQueue = new Set(); // elementIds still to ask
    let refreshAfterRunActive = false;

    function editorsInDocumentOrder() {
        return Object.keys(diagnosticsState)
            .filter(function (id) { return editors[id]; })
            .sort(function (a, b) {
                const position = editors[a].getContainerDomNode()
                    .compareDocumentPosition(editors[b].getContainerDomNode());
                return position & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1;
            });
    }

    function showsKernelMarkers(elementId) {
        const model = editors[elementId] && editors[elementId].getModel();
        return !!model && !model.isDisposed()
            && monaco.editor.getModelMarkers({ owner: DIAGNOSTICS_OWNER, resource: model.uri }).length > 0;
    }

    function queueRefreshAfterRun(elementId) {
        refreshAfterRunQueue.add(elementId);
        const ordered = editorsInDocumentOrder();
        const start = ordered.indexOf(elementId);
        if (start >= 0) {
            ordered.slice(start + 1).filter(showsKernelMarkers).forEach(function (id) {
                refreshAfterRunQueue.add(id);
            });
        }
        runRefreshAfterRunQueue();
    }

    function runRefreshAfterRunQueue() {
        if (refreshAfterRunActive || refreshAfterRunQueue.size === 0) return;
        refreshAfterRunActive = true;

        function step() {
            const next = editorsInDocumentOrder().find(function (id) { return refreshAfterRunQueue.has(id); });
            const state = next && diagnosticsState[next];
            if (!state || state.suspended) {
                // Done, or held until the run that is starting ends (setDiagnosticsSuspended).
                refreshAfterRunActive = false;
                if (!next) refreshAfterRunQueue.clear();
                return;
            }
            refreshAfterRunQueue.delete(next);
            refreshDiagnostics(next, true).then(step, step);
        }

        // On the next turn, so every editor a render lifts from suspension is lifted first.
        setTimeout(step, 0);
    }

    function scheduleDiagnostics(elementId) {
        const state = diagnosticsState[elementId];
        if (!state) return;
        if (state.timer) clearTimeout(state.timer);
        state.timer = setTimeout(function () {
            state.timer = null;
            refreshDiagnostics(elementId);
        }, DIAGNOSTICS_DELAY_MS);
    }

    function clearDiagnostics(elementId) {
        const state = diagnosticsState[elementId];
        if (state) {
            if (state.timer) {
                clearTimeout(state.timer);
                state.timer = null;
            }
            state.pending = false;
            // Invalidates any reply still in flight, so it cannot repaint what was just cleared.
            state.generation++;
            markDiagnosticsStale(state);
        }
        const editor = editors[elementId];
        if (editor) setKernelMarkers(editor.getModel(), []);
    }

    // ── Kernel semantic tokens ──────────────────────────────────────────
    // Monaco pulls semantic tokens: it asks for a model's tokens when the model is attached, after
    // an edit (debounced by Monaco itself), when the theme changes, and whenever the provider says
    // they changed. A kernel answers from a type check, so the asking follows the diagnostics rules
    // above. Nothing is asked while a cell runs, and the colors shown stay. A model is asked again
    // without an edit only when its diagnostics are (its own run ended, or it gained focus after
    // kernel state changed). Any other model whose text is unchanged since its answer gets that
    // answer back without asking. Requests from every editor go one at a time, so a run in VS Code,
    // where the host answers one request at a time, waits behind at most one of them.
    const SEMANTIC_TOKEN_TYPES = [
        'namespace', 'type', 'class', 'struct', 'enum', 'interface', 'typeParameter', 'parameter',
        'variable', 'property', 'enumMember', 'event', 'function', 'method', 'keyword', 'operator'
    ];
    const SEMANTIC_TOKEN_MODIFIERS = ['mutable', 'static'];
    const semanticTypeIndex = {};
    SEMANTIC_TOKEN_TYPES.forEach(function (t, i) { semanticTypeIndex[t] = i; });
    const semanticModifierBit = {};
    SEMANTIC_TOKEN_MODIFIERS.forEach(function (m, i) { semanticModifierBit[m] = 1 << i; });

    const modelElements = {}; // model URI → elementId of its cell editor
    // model URI → { data, version, resultId, refresh, askedVersion, askedEpoch }: the last answer,
    // the model version it was for and the id it was last handed to Monaco under, whether a fresh
    // answer is wanted for an unchanged version, and the version and diagnostics epoch the last
    // request was sent for.
    const semanticState = {};
    let semanticProvider = null;
    let semanticChanged = null;
    let semanticQueue = Promise.resolve();
    let semanticResultId = 0;

    function semanticStateFor(uri) {
        let state = semanticState[uri];
        if (!state) {
            state = { data: null, version: null, resultId: null, refresh: false, askedVersion: null, askedEpoch: -1 };
            semanticState[uri] = state;
        }
        return state;
    }

    // Monaco keeps the tokens it shows when a request fails with "busy", and clears them on null.
    function semanticBusy() {
        return new Error('busy');
    }

    // Asks Monaco for every model's tokens. Models that need no new answer get their last one.
    function announceSemanticTokensChanged() {
        if (semanticChanged) semanticChanged.fire();
    }

    // Called as a diagnostics request for model goes out. Unless a semantic request has already
    // gone out for the same text and kernel state (the edit both reacted to), ask for one too.
    function refreshSemanticTokens(model, epoch) {
        const state = semanticState[model.uri.toString()];
        if (!state) return;
        if (state.askedVersion === model.getVersionId() && state.askedEpoch === epoch) return;
        state.refresh = true;
        announceSemanticTokensChanged();
    }

    // Kernel positions are 0-based and cell-relative, measured on the text that was sent. A token
    // past the end of its line, of a type Monaco was not told about, or overlapping the one before
    // it is dropped; the rest are delta-encoded as Monaco expects.
    function encodeSemanticTokens(lineLengths, items) {
        const tokens = [];
        (items || []).forEach(function (item) {
            const type = semanticTypeIndex[item.type];
            if (type === undefined) return;
            const line = Number(item.line);
            const start = Number(item.startColumn);
            const length = Number(item.length);
            if (!(line >= 0 && line < lineLengths.length) || !(start >= 0) || !(length > 0)) return;
            if (start >= lineLengths[line]) return;
            let modifiers = 0;
            (item.modifiers || []).forEach(function (m) {
                if (semanticModifierBit[m] !== undefined) modifiers |= semanticModifierBit[m];
            });
            tokens.push([line, start, Math.min(length, lineLengths[line] - start), type, modifiers]);
        });
        tokens.sort(function (a, b) { return a[0] - b[0] || a[1] - b[1]; });

        const data = [];
        let prevLine = 0, prevStart = 0, lastLine = -1, lastEnd = 0;
        tokens.forEach(function (t) {
            if (t[0] === lastLine && t[1] < lastEnd) return;
            data.push(t[0] - prevLine, t[0] === prevLine ? t[1] - prevStart : t[1], t[2], t[3], t[4]);
            prevLine = t[0];
            prevStart = t[1];
            lastLine = t[0];
            lastEnd = t[1] + t[2];
        });
        return new Uint32Array(data);
    }

    function semanticAnswer(state) {
        state.resultId = String(++semanticResultId);
        return { resultId: state.resultId, data: state.data };
    }

    function requestSemanticTokens(model, uri, elementId, state) {
        if (model.isDisposed()) return Promise.resolve(null);
        const diagnostics = diagnosticsState[elementId];
        if (diagnostics && diagnostics.suspended) {
            state.refresh = true;
            return Promise.reject(semanticBusy());
        }
        const ref = dotnetRefs[uri];
        if (!ref) return Promise.resolve(null);

        const version = model.getVersionId();
        state.refresh = false;
        state.askedVersion = version;
        state.askedEpoch = diagnostics ? diagnostics.staleEpoch : 0;

        if (model.getLineCount() > DIAGNOSTICS_MAX_LINES) {
            state.data = null;
            state.version = version;
            return Promise.resolve(null);
        }

        const lineLengths = model.getLinesContent().map(function (line) { return line.length; });
        return ref.invokeMethodAsync('GetSemanticTokens', model.getValue()).then(function (result) {
            // A failure keeps what is shown, until the next edit or refresh asks again.
            state.version = version;
            if (!result) {
                state.data = null;
                throw semanticBusy();
            }
            state.data = encodeSemanticTokens(lineLengths, result.items);
            return semanticAnswer(state);
        }, function () {
            state.version = version;
            state.data = null;
            throw semanticBusy();
        });
    }

    // lastResultId is the id of the answer Monaco shows, or null when it shows none (a new
    // model, or one whose tokens a theme or language change cleared).
    function provideSemanticTokens(model, lastResultId) {
        const uri = model.uri.toString();
        const elementId = modelElements[uri];
        if (!elementId || !dotnetRefs[uri]) return null;

        const state = semanticStateFor(uri);
        if (!state.refresh && state.version === model.getVersionId()) {
            // Already showing the last answer: keep it rather than paint it again.
            if (!state.data || (lastResultId && lastResultId === state.resultId)) {
                return Promise.reject(semanticBusy());
            }
            return semanticAnswer(state);
        }

        return new Promise(function (resolve, reject) {
            semanticQueue = semanticQueue.then(function () {
                return requestSemanticTokens(model, uri, elementId, state).then(resolve, reject);
            });
        });
    }

    function semanticTokensProvider() {
        if (!semanticProvider) {
            semanticChanged = new monaco.Emitter();
            semanticProvider = {
                onDidChange: semanticChanged.event,
                getLegend: function () {
                    return { tokenTypes: SEMANTIC_TOKEN_TYPES, tokenModifiers: SEMANTIC_TOKEN_MODIFIERS };
                },
                provideDocumentSemanticTokens: function (model, lastResultId) {
                    return provideSemanticTokens(model, lastResultId);
                },
                releaseDocumentSemanticTokens: function () { }
            };
        }
        return semanticProvider;
    }

    // Extend the built-in C# monarch tokenizer to highlight #i "nuget: ..." directives
    // the same way Monaco highlights #r directives (as preprocessor + string).
    // The theme last handed to applyTheme(), kept so it can be defined as soon as Monaco
    // loads: a host usually knows its theme before the editor script has arrived.
    const CUSTOM_THEME = 'verso-active';
    const BASE_THEMES = ['vs', 'vs-dark', 'hc-black', 'hc-light'];
    let _themeSpec = null;
    // Whether the editors draw the kernels' semantic tokens; a theme description can turn
    // them off, as a VS Code theme without semantic highlighting does.
    let _semanticHighlighting = true;

    function applySemanticHighlighting(enabled) {
        if (enabled === _semanticHighlighting) return;
        _semanticHighlighting = enabled;
        Object.values(editors).forEach(function (ed) {
            ed.updateOptions({ 'semanticHighlighting.enabled': enabled });
        });
    }

    // Monaco reads theme colors as hex only, and paints anything else bright red rather
    // than ignoring it. Theme tokens and CSS variables can hold rgb()/rgba() as well, so
    // every color is brought to #RRGGBB or #RRGGBBAA here, and dropped if it cannot be.
    function toHexColor(value) {
        if (typeof value !== 'string') return null;
        const v = value.trim();
        let m = /^#([0-9a-f]{3,8})$/i.exec(v);
        if (m) {
            const h = m[1];
            if (h.length === 6 || h.length === 8) return '#' + h;
            if (h.length === 3 || h.length === 4) {
                return '#' + h.split('').map(function (c) { return c + c; }).join('');
            }
            return null;
        }
        m = /^rgba?\(\s*([\d.]+)[\s,]+([\d.]+)[\s,]+([\d.]+)(?:[\s,\/]+([\d.]+%?))?\s*\)$/i.exec(v);
        if (!m) return null;
        const byte = function (n) {
            const b = Math.max(0, Math.min(255, Math.round(n)));
            return (b < 16 ? '0' : '') + b.toString(16);
        };
        let hex = '#' + byte(+m[1]) + byte(+m[2]) + byte(+m[3]);
        if (m[4] !== undefined) {
            const a = m[4].slice(-1) === '%' ? parseFloat(m[4]) / 100 : parseFloat(m[4]);
            if (a < 1) hex += byte(a * 255);
        }
        return hex;
    }

    function defineCustomTheme() {
        const spec = _themeSpec;
        if (!spec) return;

        const colors = {};
        Object.keys(spec.colors || {}).forEach(function (id) {
            const hex = toHexColor(spec.colors[id]);
            if (hex) colors[id] = hex;
        });

        const rules = [];
        (spec.rules || []).forEach(function (r) {
            if (!r || typeof r.token !== 'string') return;
            const rule = { token: r.token };
            // Token colors take six or eight hex digits and no leading '#'.
            const fg = toHexColor(r.foreground);
            if (fg) rule.foreground = fg.slice(1);
            if (typeof r.fontStyle === 'string') rule.fontStyle = r.fontStyle;
            if (rule.foreground || rule.fontStyle !== undefined) rules.push(rule);
        });

        monaco.editor.defineTheme(CUSTOM_THEME, {
            base: BASE_THEMES.indexOf(spec.base) >= 0 ? spec.base : 'vs',
            inherit: spec.inherit !== false,
            rules: rules,
            colors: colors
        });
    }

    function enhanceCSharpTokenizer() {
        const langDef = monaco.languages.getLanguages().find(l => l.id === 'csharp');
        if (!langDef || !langDef.loader) return;

        // Wrap the language loader to inject our custom rules
        const originalLoader = langDef.loader;
        langDef.loader = function () {
            return originalLoader().then(function (mod) {
                const tokenizer = mod.language && mod.language.tokenizer;
                if (tokenizer && tokenizer.root) {
                    // Match #i as a preprocessor keyword, then the quoted string as a string literal.
                    // Uses two rules: one for the directive keyword, one for the string that follows.
                    tokenizer.root.unshift(
                        [/(#i)(\s+)("(?:[^"\\]|\\.)*")/, ['keyword.preprocessor', 'white', 'string']]
                    );
                }
                return mod;
            });
        };
    }

    // Initialize Monaco AMD loader
    function ensureMonaco(callback) {
        if (monacoReady) {
            callback();
            return;
        }
        readyCallbacks.push(callback);
        if (readyCallbacks.length === 1) {
            require.config({ paths: { vs: 'https://cdn.jsdelivr.net/npm/monaco-editor@0.45.0/min/vs' } });
            require(['vs/editor/editor.main'], function () {
                enhanceCSharpTokenizer();

                // The kernels own JavaScript and TypeScript diagnostics. Monaco's bundled worker
                // checks each cell as a standalone file and so flags what a notebook does on
                // purpose (a name declared in an earlier cell, top-level await, require, magic
                // lines). Its validation is turned off; its completion and hover stay.
                const tsLanguages = monaco.languages.typescript;
                if (tsLanguages) {
                    const off = { noSyntaxValidation: true, noSemanticValidation: true };
                    tsLanguages.typescriptDefaults.setDiagnosticsOptions(off);
                    tsLanguages.javascriptDefaults.setDiagnosticsOptions(off);
                }

                // Remove AMD flag so UMD libraries (Plotly, D3, Leaflet, etc.)
                // loaded from CDN skip the AMD path and assign to window directly.
                // Then lock `define` so cell output scripts (e.g. Plotly's AMD
                // workaround: `window.define = undefined`) cannot destroy it.
                // Monaco still needs define() for lazy-loading language grammars.
                if (typeof define === 'function' && define.amd) {
                    delete define.amd;
                    Object.defineProperty(window, 'define', {
                        value: define,
                        writable: false,
                        configurable: false
                    });
                }

                monacoReady = true;
                defineCustomTheme();
                readyCallbacks.forEach(cb => cb());
                readyCallbacks = [];
                onReadyCallbacks.forEach(cb => cb());
                onReadyCallbacks = [];
            });
        }
    }

    // ── Breakpoints and the stopped line ─────────────────────────────────────────────
    //
    // .NET owns which lines carry a breakpoint and where a cell is stopped; this draws them
    // and reports back when the reader changes a breakpoint, by clicking beside a line number
    // or by editing the text around one. What .NET last asked for is kept apart from the
    // editor, because the request can arrive before Monaco has loaded and the editor exists.
    const debugStates = {};   // elementId → see debugStateFor

    function debugStateFor(elementId) {
        return debugStates[elementId] || (debugStates[elementId] = {
            wanted: { enabled: false, breakpoints: [], stoppedLine: 0, callerLines: [] },
            shown: false,        // whether the editor currently has its glyph margin
            breakpoints: null,   // decorations: one mark per breakpoint, which Monaco moves with the text
            marks: null,         // decorations: the stopped line and the calls waiting on it
            hint: null,          // decorations: the faint dot under the pointer
            hintLine: 0,
            revealedLine: 0,     // the stopped line last scrolled to, so a redraw does not scroll again
            enabledKey: null,    // context key the keyboard toggle is gated on
            reported: null,      // lines told to .NET that it has not yet said back
            reportedAt: 0,
            heldBack: null,      // what .NET asked for while an answer to a newer report was due
            heldBackTimer: 0,
            history: null,       // version of the text → its breakpoint lines, so undo can put them back
            versionId: 0,        // the version of the text the breakpoints were last settled for
            textLength: -1,      // how long the text was then, to tell when an edit replaced all of it
            dotnetRef: null
        });
    }

    function cleanLines(lines, lineCount) {
        const seen = {};
        const result = [];
        (lines || []).forEach(function (line) {
            line = Math.floor(Number(line));
            if (!(line >= 1) || line > lineCount || seen[line]) return;
            seen[line] = true;
            result.push(line);
        });
        return result.sort(function (a, b) { return a - b; });
    }

    function sameLines(a, b) {
        if (a.length !== b.length) return false;
        for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
        return true;
    }

    function forgetReport(state) {
        state.reported = null;
        state.heldBack = null;
        if (state.heldBackTimer) {
            clearTimeout(state.heldBackTimer);
            state.heldBackTimer = 0;
        }
    }

    // Where the breakpoint marks are now, which after an edit is not where they were put.
    function breakpointLines(state, lineCount) {
        if (!state.breakpoints) return [];
        return cleanLines(state.breakpoints.getRanges().map(function (range) {
            return range.startLineNumber;
        }), lineCount);
    }

    // Anchored to the first character of the line's code rather than to the line, so a line
    // break typed in front of that code carries the breakpoint down with it. While debugging is
    // off the mark is kept with nothing drawn for it, so it still moves with every edit and is
    // on its own code again when debugging comes back on.
    function breakpointDecoration(model, line, visible) {
        const column = model.getLineFirstNonWhitespaceColumn(line);
        const options = {
            description: 'verso-breakpoint',
            stickiness: monaco.editor.TrackedRangeStickiness.NeverGrowsWhenTypingAtEdges
        };
        if (visible) options.glyphMarginClassName = 'verso-debug-breakpoint';
        return {
            range: column > 0
                ? new monaco.Range(line, column, line, column + 1)
                : new monaco.Range(line, 1, line, 1),
            options: options
        };
    }

    function setBreakpointMarks(state, model, lines) {
        const visible = !!state.wanted.enabled;
        state.breakpoints.set(lines.map(function (line) { return breakpointDecoration(model, line, visible); }));
    }

    function wholeLineDecoration(line, lineClass, glyphClass) {
        return {
            range: new monaco.Range(line, 1, line, 1),
            options: {
                description: lineClass,
                isWholeLine: true,
                className: lineClass,
                glyphMarginClassName: glyphClass
            }
        };
    }

    function setBreakpointHint(state, line) {
        if (!state.hint || state.hintLine === line) return;
        state.hintLine = line;
        state.hint.set(line ? [{
            range: new monaco.Range(line, 1, line, 1),
            options: { description: 'verso-breakpoint-hint', glyphMarginClassName: 'verso-debug-breakpoint-hint' }
        }] : []);
    }

    // The nearest ancestor that scrolls, or null when the page itself does.
    function scrollParentOf(element) {
        for (let el = element.parentElement; el && el !== document.body; el = el.parentElement) {
            const overflow = getComputedStyle(el).overflowY;
            if ((overflow === 'auto' || overflow === 'scroll') && el.scrollHeight > el.clientHeight) return el;
        }
        return null;
    }

    // Brings the line a cell stopped at to where it can be read. The editor scrolls inside
    // itself only past the cell line limit, so it is usually the notebook that has to move.
    function revealStoppedLine(elementId, line) {
        const editor = editors[elementId];
        const container = document.getElementById(elementId);
        if (!editor || !container || !container.offsetParent) return;

        editor.revealLineInCenterIfOutsideViewport(line);
        requestAnimationFrame(function () {
            if (editors[elementId] !== editor) return;
            const lineHeight = editor.getOption(monaco.editor.EditorOption.lineHeight) || 18;
            const top = container.getBoundingClientRect().top
                + editor.getTopForLineNumber(line) - editor.getScrollTop();
            const scroller = scrollParentOf(container);
            const bounds = scroller ? scroller.getBoundingClientRect() : { top: 0, bottom: window.innerHeight };
            const viewTop = Math.max(bounds.top, 0);
            const viewBottom = Math.min(bounds.bottom, window.innerHeight);
            // Already readable, with a line to spare above and below.
            if (top >= viewTop + lineHeight && top + 2 * lineHeight <= viewBottom) return;
            const delta = top - (viewTop + (viewBottom - viewTop) / 2);
            (scroller || window).scrollBy({ top: delta, behavior: 'smooth' });
        });
    }

    function applyDebugState(elementId) {
        const editor = editors[elementId];
        const state = debugStates[elementId];
        const model = editor && editor.getModel();
        if (!model || !state || !state.breakpoints) return;

        const wanted = state.wanted;
        const lineCount = model.getLineCount();

        const toggled = state.shown !== wanted.enabled;
        if (toggled) {
            state.shown = wanted.enabled;
            editor.updateOptions({ glyphMargin: wanted.enabled });
            if (state.enabledKey) state.enabledKey.set(wanted.enabled);
            if (!wanted.enabled) setBreakpointHint(state, 0);
        }

        // Left alone when they already stand where they are wanted, so marks that have moved
        // with an edit are not reset to the lines they were first put on. Kept while debugging
        // is off as well, and redrawn in place when it is turned on or off to show or hide them.
        const lines = cleanLines(wanted.breakpoints, lineCount);
        if (toggled || !sameLines(lines, breakpointLines(state, lineCount))
            || state.breakpoints.length !== lines.length) {
            setBreakpointMarks(state, model, lines);
        }

        // Lines kept past the end of the text while debugging was off, in case that text came
        // back, are given up once it is on again and they still have nowhere to go. Only an
        // editor that was holding them does this. One being drawn for the first time has kept
        // nothing, and gives up nothing on the strength of the text it happened to start with.
        if (toggled && state.drawn && wanted.enabled
            && !sameLines(lines, cleanLines(wanted.breakpoints, Infinity))) {
            reportBreakpoints(state, lines);
        }
        state.drawn = true;

        const stopped = wanted.enabled ? cleanLines([wanted.stoppedLine], lineCount)[0] || 0 : 0;
        const marks = [];
        if (wanted.enabled) {
            cleanLines(wanted.callerLines, lineCount).forEach(function (line) {
                if (line !== stopped) {
                    marks.push(wholeLineDecoration(line, 'verso-debug-caller-line', 'verso-debug-caller-glyph'));
                }
            });
        }
        if (stopped) marks.push(wholeLineDecoration(stopped, 'verso-debug-stopped-line', 'verso-debug-stopped-glyph'));
        state.marks.set(marks);

        if (stopped && stopped !== state.revealedLine) revealStoppedLine(elementId, stopped);
        state.revealedLine = stopped;
    }

    // How long an answer to a report can reasonably still be on its way back.
    const reportAnswerWindowMs = 2000;

    function reportBreakpoints(state, lines) {
        state.wanted.breakpoints = lines;
        state.reported = lines.slice();
        state.reportedAt = Date.now();
        if (state.dotnetRef) {
            state.dotnetRef.invokeMethodAsync('OnBreakpointsEdited', lines)
                .catch(function () { /* component disposed */ });
        }
    }

    // Runs once the answer to a report is overdue. A newer report since then starts the wait
    // again, since it is that one's answer the held-back lines would now be older than.
    function drawHeldBack(elementId, state) {
        state.heldBackTimer = 0;
        const wait = reportAnswerWindowMs - (Date.now() - state.reportedAt);
        if (state.reported && wait > 0) {
            state.heldBackTimer = setTimeout(function () { drawHeldBack(elementId, state); }, wait);
            return;
        }

        const held = state.heldBack;
        forgetReport(state);
        if (held && debugStates[elementId] === state) {
            takeWanted(state, held);
            applyDebugState(elementId);
        }
    }

    // Takes what .NET asks for. Lines that differ from those held were changed somewhere else,
    // such as in the Debug panel, and an undo must not bring back what was there before that,
    // so the lines remembered for undo are let go.
    function takeWanted(state, wanted) {
        if (state.history && !sameLines(cleanLines(wanted.breakpoints, Infinity), cleanLines(state.wanted.breakpoints, Infinity))) {
            state.history.clear();
        }
        state.wanted = wanted;
    }

    function toggleBreakpoint(elementId, line) {
        const editor = editors[elementId];
        const state = debugStates[elementId];
        const model = editor && editor.getModel();
        if (!model || !state || !state.wanted.enabled) return;

        const lineCount = model.getLineCount();
        if (!(line >= 1) || line > lineCount) return;

        const lines = breakpointLines(state, lineCount);
        const at = lines.indexOf(line);
        if (at >= 0) lines.splice(at, 1); else lines.push(line);
        lines.sort(function (a, b) { return a - b; });

        // Drawn at once rather than when .NET answers, so the click feels like a click. An undo
        // after this must not take away a breakpoint just set or bring back one just removed.
        setBreakpointMarks(state, model, lines);
        state.history.clear();
        reportBreakpoints(state, lines);
    }

    // How many versions of a cell's text its breakpoint lines are remembered for.
    const breakpointHistoryLimit = 200;

    function rememberBreakpoints(state, versionId, lines) {
        state.history.set(versionId, lines);
        if (state.history.size > breakpointHistoryLimit) {
            state.history.delete(state.history.keys().next().value);
        }
    }

    // Whether a single edit took out everything the text held before it, as selecting all and
    // pasting over it or cutting it does. Measured in the model's own offsets, which count a
    // line break as the model writes it. Anything put into an empty text replaces all of it.
    function replacesWholeText(e, previousLength) {
        const changes = e.changes;
        return previousLength >= 0 && !!changes && changes.length === 1
            && changes[0].rangeOffset === 0 && changes[0].rangeLength === previousLength;
    }

    // An edit above a breakpoint moves its mark with the code. .NET is still holding the old
    // line numbers, and the kernel is given those, so it has to be told. That holds while
    // debugging is off too, or turning it back on would hand the kernel lines that now hold
    // other code.
    function reportMovedBreakpoints(elementId, e) {
        const editor = editors[elementId];
        const state = debugStates[elementId];
        const model = editor && editor.getModel();
        if (!model || !state || !state.breakpoints) return;
        e = e || {};

        const lineCount = model.getLineCount();
        const previousLength = state.textLength;
        state.textLength = model.getValueLength();

        // The lines as they stood before this edit belong to the version of the text it leaves,
        // which is the version an undo returns to. Monaco does not put marks back on undo, and a
        // mark whose first character was deleted has already been pushed onto other code.
        const versionId = model.getAlternativeVersionId();
        rememberBreakpoints(state, state.versionId, cleanLines(state.wanted.breakpoints, Infinity));
        state.versionId = versionId;

        // The lines to keep, when this edit says where they belong rather than the marks do.
        let held = null;
        if ((e.isUndoing || e.isRedoing) && state.history.has(versionId)) {
            held = state.history.get(versionId).slice();
            setBreakpointMarks(state, model, cleanLines(held, lineCount));
        } else if (e.isFlush || replacesWholeText(e, previousLength)) {
            // Replacing the whole text (a reload, a tool rewriting the cell, pasting over all of
            // it) throws every mark away with it, which is not the reader removing their
            // breakpoints. They go back on the lines they were on, since nothing says where
            // their code went.
            held = cleanLines(state.wanted.breakpoints, Infinity);
            applyDebugState(elementId);
            setBreakpointMarks(state, model, cleanLines(held, lineCount));
        }

        let lines;
        if (held) {
            // Those past the new end are given up while debugging is on. While it is off they
            // are kept, out of sight, for when the text comes back, as it does when a cut is
            // pasted back or a rewrite is undone. They go at the next ordinary edit, or when
            // debugging is turned on and they still do not fit.
            lines = state.wanted.enabled ? cleanLines(held, lineCount) : held;
        } else {
            lines = breakpointLines(state, lineCount);

            // Two marks land on one line when the line between them is deleted.
            if (state.breakpoints.length !== lines.length) {
                setBreakpointMarks(state, model, lines);
            }
        }

        if (!sameLines(lines, cleanLines(state.wanted.breakpoints, Infinity))) {
            reportBreakpoints(state, lines);
        }
    }

    function wireDebugGutter(elementId, editor, dotnetRef) {
        const state = debugStateFor(elementId);
        state.dotnetRef = dotnetRef;
        state.breakpoints = editor.createDecorationsCollection();
        state.marks = editor.createDecorationsCollection();
        state.hint = editor.createDecorationsCollection();
        state.shown = false;
        state.drawn = false;
        state.history = new Map();
        state.versionId = editor.getModel().getAlternativeVersionId();
        state.textLength = editor.getModel().getValueLength();

        const glyphMargin = monaco.editor.MouseTargetType.GUTTER_GLYPH_MARGIN;
        function gutterLine(e) {
            if (!state.wanted.enabled || !e.target || e.target.type !== glyphMargin) return 0;
            if (e.target.detail && e.target.detail.isAfterLines) return 0;
            return (e.target.position && e.target.position.lineNumber) || 0;
        }

        editor.onMouseDown(function (e) {
            const line = gutterLine(e);
            if (!line || !e.event.leftButton) return;
            toggleBreakpoint(elementId, line);
        });
        editor.onMouseMove(function (e) { setBreakpointHint(state, gutterLine(e)); });
        editor.onMouseLeave(function () { setBreakpointHint(state, 0); });

        // The gutter is a pointer target only, so the same toggle is on a key for whoever is
        // not using one. Gated on this editor's own focus for the reason the run chords are.
        const focusKeyName = 'versoEditorFocused_' + elementId.replace(/[^a-zA-Z0-9]/g, '_');
        const enabledKeyName = 'versoDebugGutter_' + elementId.replace(/[^a-zA-Z0-9]/g, '_');
        state.enabledKey = editor.createContextKey(enabledKeyName, false);
        editor.addCommand(
            monaco.KeyCode.F9,
            function () {
                const position = editor.getPosition();
                if (position) toggleBreakpoint(elementId, position.lineNumber);
            },
            focusKeyName + ' && ' + enabledKeyName
        );

        applyDebugState(elementId);
    }

    // Whether every editor inside a cell has been given its content height. create()
    // sets that height inline once Monaco can measure a line; until then the host is
    // zero-high and the cell measures far shorter than it will end up. A cell with no
    // editor in it, which is what a collapsed or display-only cell looks like, is
    // sized as soon as it is on screen.
    function editorsSized(cell) {
        const hosts = cell.querySelectorAll('.verso-monaco-editor');
        for (let i = 0; i < hosts.length; i++) {
            if (!hosts[i].style.height) return false;
        }
        return true;
    }

    // Eagerly start loading Monaco at page load so it is fully initialized
    // (and define.amd removed) before any notebook opens.  This prevents
    // <script> tags in saved cell outputs from interfering with the AMD
    // module loader — by the time outputs render, Monaco no longer needs
    // the define function.
    ensureMonaco(function () {});

    return {
        // Returns a Promise that resolves when Monaco is fully loaded and
        // define.amd has been removed.  Resolves immediately if already ready.
        waitForReady: function () {
            return new Promise(function (resolve) {
                if (monacoReady) { resolve(); }
                else { onReadyCallbacks.push(resolve); }
            });
        },

        create: function (elementId, options, dotnetRef) {
            // Set up before Monaco loads, so a suspension .NET sends in the meantime is kept.
            if (dotnetRef) {
                diagnosticsStateFor(elementId).suspended = !!options.diagnosticsSuspended;
                if (options.debug) debugStateFor(elementId).wanted = options.debug;
            }

            ensureMonaco(function () {
                const container = document.getElementById(elementId);
                if (!container) return;

                const editor = monaco.editor.create(container, {
                    value: options.value || '',
                    language: options.language || 'csharp',
                    theme: _currentTheme,
                    readOnly: options.readOnly || false,
                    minimap: { enabled: false },
                    scrollBeyondLastLine: false,
                    lineNumbers: 'on',
                    glyphMargin: false,
                    folding: false,
                    lineDecorationsWidth: 10,
                    lineNumbersMinChars: 3,
                    renderLineHighlight: 'line',
                    automaticLayout: true,
                    // Standalone themes leave semantic highlighting off; the kernels supply the tokens.
                    'semanticHighlighting.enabled': _semanticHighlighting,
                    fontSize: _editorSettings.fontSize,
                    fontFamily: _editorSettings.fontFamily,
                    fontLigatures: _editorSettings.fontLigatures,
                    scrollbar: {
                        vertical: 'auto',
                        horizontal: 'auto',
                        verticalScrollbarSize: 10,
                        horizontalScrollbarSize: 10,
                        alwaysConsumeMouseWheel: false
                    }
                });

                // Size the editor to its content. Returns false when Monaco cannot measure yet —
                // an editor created inside a display:none container (the custom-layout cell pool,
                // before a cell is portaled into a visible slot) reports a 0 lineHeight, and
                // sizing then would lock it at the padding height even after it becomes visible.
                function applyHeight() {
                    const lineHeight = editor.getOption(monaco.editor.EditorOption.lineHeight);
                    if (!lineHeight) return false;
                    const maxLines = cellMaxLines();
                    const contentHeight = editor.getContentHeight();
                    const lineCount = editor.getModel().getLineCount();
                    // A cell neither wraps nor has view zones, so whatever its content measures
                    // beyond its lines is the horizontal scrollbar. The limit counts lines, so a
                    // cell of exactly the limit with one long line still shows every line.
                    const scrollbar = Math.max(0, contentHeight - lineCount * lineHeight);
                    const height = editorHeight(contentHeight, lineHeight, 10, maxLines, scrollbar) + 'px';
                    if (container.style.height !== height) {
                        container.style.height = height;
                        editor.layout();
                    }
                    reportLineLimit(maxLines > 0 && lineCount > maxLines, lineCount, maxLines);
                    return true;
                }

                // Tells the cell when its content no longer fits under the limit, so it can say
                // how much is out of view and where the limit is changed. Sent only on a change.
                // Starts as the not-clipped report, so a cell that fits says nothing on open.
                let lastLimitReport = '';
                function reportLineLimit(clipped, lineCount, maxLines) {
                    if (!dotnetRef) return;
                    const report = clipped ? lineCount + '/' + maxLines : '';
                    if (report === lastLimitReport) return;
                    lastLimitReport = report;
                    dotnetRef.invokeMethodAsync('OnLineLimitChanged', clipped, lineCount, maxLines)
                        .catch(function () { /* component disposed */ });
                }

                // When created hidden, retry for a short, bounded window until the editor is on
                // screen and measurable. The bound matters: a layout that never portals a pooled
                // cell would otherwise spin forever. relayout() re-runs this when the portal moves
                // the cell into a slot, so a cell that becomes visible later still sizes correctly.
                function updateHeight() {
                    if (applyHeight()) return;
                    let tries = 0;
                    (function retry() {
                        if (!layoutFns[elementId]) return; // editor disposed mid-window
                        if (applyHeight() || tries++ > 60) return;
                        requestAnimationFrame(retry);
                    })();
                }
                layoutFns[elementId] = updateHeight;

                // Content height changes on more than edits: a horizontal scrollbar appearing,
                // a font change, a view zone. This is the event Monaco raises for all of them.
                editor.onDidContentSizeChange(function (e) {
                    if (e.contentHeightChanged) updateHeight();
                });

                editor.onDidChangeModelContent(function (e) {
                    if (dotnetRef) {
                        const value = editor.getValue();
                        dotnetRef.invokeMethodAsync('OnContentChanged', value);
                        // Text set from .NET (a reload, a tool editing many cells) would otherwise
                        // start a compile in every editor at once. Only the editor being typed in
                        // asks now; the rest have a new version and ask when next focused.
                        const state = diagnosticsState[elementId];
                        if (!state || !state.applyingValue || editor.hasTextFocus()) {
                            scheduleDiagnostics(elementId);
                        }
                        reportMovedBreakpoints(elementId, e);
                    }
                });

                updateHeight();

                // Editors created inside the custom-layout cell pool start hidden (display:none),
                // so the initial layout measures a zero-size box; Monaco's own automaticLayout
                // ResizeObserver does not reliably re-fire when the cell is later portaled into a
                // visible slot (timing varies by host, and the portal-mount relayout can race the
                // editor's async creation). Watch the container directly and re-apply the height
                // the first time it actually has a size, then stop. This is the timing-independent
                // backstop that makes a freshly added cell come up at full height everywhere.
                if (window.ResizeObserver) {
                    const ro = new ResizeObserver(function () {
                        if (container.clientHeight > 0 || container.offsetParent !== null) {
                            if (applyHeight()) {
                                ro.disconnect();
                                delete visibilityObservers[elementId];
                            }
                        }
                    });
                    ro.observe(container);
                    visibilityObservers[elementId] = ro;
                }

                // Register keyboard shortcuts that call back to .NET
                if (dotnetRef) {
                    // Every cell's editor shares Monaco's single global keybinding service, so
                    // registering the same chord (e.g. Shift+Enter) on each editor with no
                    // condition makes the resolver keep only the last registration: the shortcut
                    // then always fires against the last-created cell instead of the focused one.
                    // Gate each command on a context key that is true only while this editor holds
                    // text focus, so the chords resolve to the focused cell. The key name is unique
                    // per editor and sanitised, since '-' is an operator in a when expression.
                    const focusKeyName = 'versoEditorFocused_' + elementId.replace(/[^a-zA-Z0-9]/g, '_');
                    const focusKey = editor.createContextKey(focusKeyName, false);
                    // Track edit mode in .NET: while the editor holds focus the notebook is in
                    // edit mode and its command-mode keys (a/b/x, arrows) must stand down so those
                    // letters edit code instead of mutating the notebook.
                    editor.onDidFocusEditorText(function () {
                        focusKey.set(true);
                        dotnetRef.invokeMethodAsync('OnEditorActionShortcut', 'focus');
                        // Variable-dependent kernels (SQL, HTTP, HTML) change their answer when
                        // another cell runs, not when this text changes; refresh as the user
                        // comes back to the cell.
                        refreshDiagnostics(elementId, true);
                    });
                    editor.onDidBlurEditorText(function () { focusKey.set(false); });

                    editor.addCommand(
                        monaco.KeyMod.Shift | monaco.KeyCode.Enter,
                        function () { dotnetRef.invokeMethodAsync('OnEditorActionShortcut', 'run-and-select-below'); },
                        focusKeyName
                    );
                    editor.addCommand(
                        monaco.KeyMod.CtrlCmd | monaco.KeyCode.Enter,
                        function () { dotnetRef.invokeMethodAsync('OnEditorActionShortcut', 'run-and-stay'); },
                        focusKeyName
                    );
                    editor.addCommand(
                        monaco.KeyMod.Alt | monaco.KeyCode.Enter,
                        function () { dotnetRef.invokeMethodAsync('OnEditorActionShortcut', 'run-and-insert-below'); },
                        focusKeyName
                    );
                    editor.addCommand(
                        monaco.KeyCode.Escape,
                        function () {
                            // Leave edit mode: move focus to the notebook so command-mode keys work
                            // immediately (Jupyter-style). Blurring the editor fires the widget-blur
                            // handler below, which notifies .NET to leave edit mode.
                            const notebook = container.closest('.verso-notebook');
                            if (notebook) notebook.focus();
                            dotnetRef.invokeMethodAsync('OnEditorActionShortcut', 'escape');
                        },
                        focusKeyName + ' && !suggestWidgetVisible && !parameterHintsVisible'
                    );

                    // When the editor loses focus (e.g. the user clicks another cell), notify
                    // .NET so render-only cells (Markdown, etc.) render. onDidBlurEditorWidget
                    // (not ...EditorText) does not fire when focus moves to the suggestion or
                    // parameter-hint widget, so in-editor completions do not trigger a render.
                    editor.onDidBlurEditorWidget(function () {
                        dotnetRef.invokeMethodAsync('OnEditorActionShortcut', 'blur');
                    });
                }

                editors[elementId] = editor;
                if (dotnetRef) wireDebugGutter(elementId, editor, dotnetRef);

                // Store dotnetRef keyed by model URI for hover/completion routing
                const modelUri = editor.getModel().uri.toString();
                if (dotnetRef) {
                    dotnetRefs[modelUri] = dotnetRef;
                    modelElements[modelUri] = elementId;
                }
                registerProviders(options.language || 'csharp');
            });
        },

        dispose: function (elementId) {
            clearDiagnostics(elementId);
            delete diagnosticsState[elementId];
            if (debugStates[elementId]) forgetReport(debugStates[elementId]);
            delete debugStates[elementId];
            refreshAfterRunQueue.delete(elementId);
            const editor = editors[elementId];
            if (editor) {
                const modelUri = editor.getModel()?.uri?.toString();
                if (modelUri) {
                    delete dotnetRefs[modelUri];
                    delete modelElements[modelUri];
                    delete semanticState[modelUri];
                }
                editor.dispose();
                delete editors[elementId];
                delete layoutFns[elementId];
            }
            const observer = visibilityObservers[elementId];
            if (observer) {
                observer.disconnect();
                delete visibilityObservers[elementId];
            }
        },

        // Creates a read-only side-by-side (or inline) diff editor comparing two source strings.
        // Diff editors are display-only: no completion providers, keyboard shortcuts, or .NET
        // callbacks are wired, and content never changes after creation.
        createDiffEditor: function (elementId, options) {
            ensureMonaco(function () {
                const container = document.getElementById(elementId);
                if (!container) return;

                const originalModel = monaco.editor.createModel(options.originalValue || '', options.language || 'csharp');
                const modifiedModel = monaco.editor.createModel(options.modifiedValue || '', options.language || 'csharp');
                const editor = monaco.editor.createDiffEditor(container, {
                    theme: _currentTheme,
                    readOnly: true,
                    originalEditable: false,
                    renderSideBySide: options.renderSideBySide !== false,
                    minimap: { enabled: false },
                    scrollBeyondLastLine: false,
                    lineNumbers: 'on',
                    glyphMargin: false,
                    folding: false,
                    lineDecorationsWidth: 10,
                    lineNumbersMinChars: 3,
                    renderOverviewRuler: false,
                    automaticLayout: true,
                    fontSize: _editorSettings.fontSize,
                    fontFamily: _editorSettings.fontFamily,
                    fontLigatures: _editorSettings.fontLigatures,
                    scrollbar: {
                        vertical: 'auto',
                        horizontal: 'auto',
                        verticalScrollbarSize: 10,
                        horizontalScrollbarSize: 10,
                        alwaysConsumeMouseWheel: false
                    }
                });
                editor.setModel({ original: originalModel, modified: modifiedModel });
                diffEditors[elementId] = { editor: editor, originalModel: originalModel, modifiedModel: modifiedModel };

                // Size to content like create()'s applyHeight, using the taller side. The diff
                // view mounts its editors only while visible, but the first measure can still
                // race Monaco's async setup, so keep a short bounded retry.
                function applyHeight() {
                    const originalEditor = editor.getOriginalEditor();
                    const modifiedEditor = editor.getModifiedEditor();
                    const lineHeight = modifiedEditor.getOption(monaco.editor.EditorOption.lineHeight);
                    if (!lineHeight) return false;
                    const contentHeight = Math.max(originalEditor.getContentHeight(), modifiedEditor.getContentHeight());
                    const height = editorHeight(contentHeight, lineHeight, 14, diffMaxLines) + 'px';
                    if (container.style.height !== height) {
                        container.style.height = height;
                        editor.layout();
                    }
                    return true;
                }

                function updateHeight() {
                    if (applyHeight()) return;
                    let tries = 0;
                    (function retry() {
                        if (!diffEditors[elementId]) return; // disposed mid-window
                        if (applyHeight() || tries++ > 60) return;
                        requestAnimationFrame(retry);
                    })();
                }

                // The diff is computed after the editor is created, and it is what adds the
                // padding that lines up the two sides and, inline, the deleted lines. Both
                // change the content height after the first measure.
                [editor.getOriginalEditor(), editor.getModifiedEditor()].forEach(function (side) {
                    side.onDidContentSizeChange(function (e) {
                        if (e.contentHeightChanged) updateHeight();
                    });
                });

                updateHeight();
            });
        },

        disposeDiffEditor: function (elementId) {
            const entry = diffEditors[elementId];
            if (!entry) return;
            entry.editor.dispose();
            entry.originalModel.dispose();
            entry.modifiedModel.dispose();
            delete diffEditors[elementId];
        },

        // Focuses an element by id, used by overlay surfaces to capture keyboard events
        // (e.g. Escape-to-close) as soon as they mount.
        focusElement: function (elementId) {
            const el = document.getElementById(elementId);
            if (el) el.focus();
        },

        // Scrolls an element into view by id, for walking a list of anchors (the diff
        // view's prev/next change). 'start' rather than 'nearest' so a change already
        // partly visible still moves to the top, which is what makes stepping feel like
        // stepping rather than nothing happening.
        scrollElementIntoView: function (elementId) {
            const el = document.getElementById(elementId);
            if (el) el.scrollIntoView({ block: 'start', behavior: 'smooth' });
        },

        // Re-measure and re-lay-out an editor. Used after a custom layout portals a cell from the
        // hidden pool into a visible slot: the editor may have been created while unmeasurable, so
        // re-running its height updater now that it is on-screen restores the correct size.
        relayout: function (elementId) {
            const update = layoutFns[elementId];
            if (update) { update(); return; }
            const editor = editors[elementId];
            if (editor) editor.layout();
        },

        relayoutAll: function () {
            Object.keys(layoutFns).forEach(function (id) {
                try { layoutFns[id](); } catch (e) { /* editor torn down mid-flight */ }
            });
        },

        getValue: function (elementId) {
            const editor = editors[elementId];
            return editor ? editor.getValue() : '';
        },

        setValue: function (elementId, value) {
            const editor = editors[elementId];
            if (editor && editor.getValue() !== value) {
                const state = diagnosticsState[elementId];
                if (state) state.applyingValue = true;
                try {
                    editor.setValue(value);
                } finally {
                    if (state) state.applyingValue = false;
                }
            }
        },

        setLanguage: function (elementId, language) {
            const editor = editors[elementId];
            if (editor) {
                const model = editor.getModel();
                if (model && monaco.editor.getModel(model.uri)) {
                    // The previous kernel's diagnostics and tokens say nothing about the new language.
                    clearDiagnostics(elementId);
                    const semantic = semanticState[model.uri.toString()];
                    if (semantic) semantic.refresh = true;
                    monaco.editor.setModelLanguage(model, language);
                    registerProviders(language);
                }
            }
        },

        // Ask the kernel for this editor's diagnostics now.
        refreshDiagnostics: function (elementId) {
            refreshDiagnostics(elementId);
        },

        // This editor's cell has finished running: ask again for it and every cell below it
        // that is showing kernel markers.
        refreshAfterRun: function (elementId) {
            queueRefreshAfterRun(elementId);
        },

        clearDiagnostics: function (elementId) {
            clearDiagnostics(elementId);
        },

        // While suspended no request is issued; a refresh asked for in the meantime runs once
        // the suspension lifts.
        setDiagnosticsSuspended: function (elementId, suspended) {
            const state = diagnosticsState[elementId];
            if (!state) return;
            // A run that just ended may have changed what other cells' code refers to.
            if (state.suspended && !suspended) markDiagnosticsStale(state);
            state.suspended = !!suspended;
            if (!state.suspended && state.pending) {
                // Joins the walk after a run, so the cells a run held back are asked in order.
                refreshAfterRunQueue.add(elementId);
            }
            if (!state.suspended) runRefreshAfterRunQueue();
            // Tokens an edit asked for during the run.
            const editor = editors[elementId];
            const model = editor && editor.getModel();
            const semantic = model && semanticState[model.uri.toString()];
            if (!state.suspended && semantic && semantic.refresh) {
                announceSemanticTokensChanged();
            }
        },

        setTheme: function (theme) {
            _themeSpec = null;
            _currentTheme = theme || 'vs';
            if (monacoReady) {
                monaco.editor.setTheme(_currentTheme);
            }
        },

        // Themes every editor from a description the host builds out of its own theme:
        //   base   one of 'vs', 'vs-dark', 'hc-black', 'hc-light'; supplies whatever the
        //          description leaves out
        //   inherit false to take only the base's light/dark defaults and none of its
        //          syntax rules, for a description whose rules are complete
        //   colors Monaco color id -> CSS color ('editor.background', ...)
        //   rules  [{ token, foreground, fontStyle }] in Monaco's token names
        //   semanticHighlighting  false to draw the kernels' semantic tokens not at all
        // Calling it again replaces the previous description.
        applyTheme: function (spec) {
            if (!spec) return;
            _themeSpec = spec;
            applySemanticHighlighting(spec.semanticHighlighting !== false);
            _currentTheme = CUSTOM_THEME;
            if (monacoReady) {
                defineCustomTheme();
                monaco.editor.setTheme(CUSTOM_THEME);
            }
        },

        // Shows or hides the breakpoint gutter, and draws the breakpoints, the line a cell is
        // stopped at and the lines waiting on it. Kept until the editor exists when it does not yet.
        setDebugState: function (elementId, wanted) {
            const state = debugStateFor(elementId);
            wanted = wanted || { enabled: false, breakpoints: [], stoppedLine: 0, callerLines: [] };

            // .NET says back every set of lines it is told. When several are reported in quick
            // succession, as when lines are typed above a breakpoint, the earlier ones come back
            // after the marks have moved on, and drawing them would pull a mark off its code. So
            // while the answer to the latest report is still due, lines that differ from it are
            // held back, and everything else in the request (the mode, the stopped line) is
            // taken. If that answer never comes, what was held back is drawn after all, because
            // it was a change made somewhere else.
            if (state.reported) {
                if (sameLines(cleanLines(wanted.breakpoints, Infinity), state.reported)) {
                    forgetReport(state);
                } else if (Date.now() - state.reportedAt < reportAnswerWindowMs) {
                    state.heldBack = wanted;
                    if (!state.heldBackTimer) {
                        state.heldBackTimer = setTimeout(function () { drawHeldBack(elementId, state); }, reportAnswerWindowMs);
                    }
                    wanted = Object.assign({}, wanted, { breakpoints: state.reported });
                } else {
                    forgetReport(state);
                }
            }

            takeWanted(state, wanted);
            applyDebugState(elementId);
        },

        focus: function (elementId) {
            const editor = editors[elementId];
            if (editor) {
                editor.focus();
            }
        },

        focusByContainer: function (containerSelector) {
            const container = document.querySelector(containerSelector);
            if (!container) return;
            const editorEl = container.querySelector('.verso-monaco-editor');
            if (!editorEl) return;
            const editor = editors[editorEl.id];
            if (!editor) return;
            // Defer focus until the current key event has fully finished. This path runs when
            // the user presses Enter in command mode to start editing; focusing synchronously
            // would let that same Enter land in the editor as a newline. By the next tick the
            // Enter has already been handled on the notebook container (a div, where it does
            // nothing), so the editor receives only the keystrokes typed afterwards.
            setTimeout(function () { editor.focus(); }, 0);
        },

        scrollToSelected: function () {
            // Poll across animation frames until the selected cell is both placed and
            // sized, then scroll to it. Both halves of that wait are needed.
            //
            // Placed: in the custom portaling layouts every cell is first rendered inside
            // a hidden pool (display:none, so offsetHeight is 0) and only moved into a
            // visible slot once the layout HTML regenerates. For a newly added cell that
            // regeneration is a full round trip on the server host (over the circuit), so
            // a fixed delay or a bare offsetHeight check can fire while the cell is still
            // pooled, where scrollIntoView does nothing. Non-portaling layouts have no
            // pool, so the closest() check is null.
            //
            // Sized: selecting a cell can swap a short rendered preview for an editor, and
            // the editor's own height lands later again, once Monaco has been created and
            // can measure a line. Scrolling in between measures a cell hundreds of pixels
            // shorter than it ends up, and a smooth scroll fixes its destination at that
            // moment rather than following the element, so the cell settles with its
            // bottom below the fold. The last cell shows this worst: there is nothing
            // after it to scroll up into view.
            //
            // The cap bounds both waits. A cell that is at least placed is still worth
            // scrolling to, so a never-measurable editor costs accuracy rather than the
            // whole reveal.
            let tries = 0;
            (function retry() {
                const el = document.querySelector('.verso-cell--selected');
                const placed = el && !el.closest('.verso-cell-pool') && el.offsetHeight > 0;
                if (placed && editorsSized(el)) {
                    el.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
                    return;
                }
                if (tries++ > 180) { // ~3s at 60fps
                    // Out of patience: scroll to it anyway, but never to a hidden node.
                    if (placed) el.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
                    return;
                }
                requestAnimationFrame(retry);
            })();
        },

        updateEditorSettings: function (settings) {
            Object.assign(_editorSettings, settings);
            const opts = {};
            if (settings.fontSize !== undefined) opts.fontSize = settings.fontSize;
            if (settings.fontFamily !== undefined) opts.fontFamily = settings.fontFamily;
            if (settings.fontLigatures !== undefined) opts.fontLigatures = settings.fontLigatures;
            Object.values(editors).forEach(function (ed) { ed.updateOptions(opts); });
            Object.values(diffEditors).forEach(function (entry) { entry.editor.updateOptions(opts); });
            // A font change resizes through onDidContentSizeChange; a new limit alone does not.
            if (settings.maxLines !== undefined) {
                Object.values(layoutFns).forEach(function (fn) { try { fn(); } catch (e) { } });
            }
        }
    };
})();
