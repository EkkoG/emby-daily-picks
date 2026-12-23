define(['loading', 'toast', 'emby-input', 'emby-button', 'emby-select', 'emby-checkbox'], function (loading, toast) {
    'use strict';

    var PLUGIN_ID = '8b4d7e2a-3f1c-4a9e-b62d-9c5f0e81a4b2';

    function escapeHtml(s) {
        if (s == null) return '';
        return String(s)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function parseCsv(s) {
        return String(s || '')
            .split(/[,，;；\n\r]+/)
            .map(function (x) { return x.trim(); })
            .filter(Boolean);
    }

    function normUid(id) {
        return String(id || '').trim().replace(/-/g, '').toLowerCase();
    }

    function parseBoundedNumber(raw, fallback, min, max, isFloat) {
        var str = raw == null ? '' : String(raw).trim();
        if (str === '') return fallback;
        var val = isFloat ? parseFloat(str) : parseInt(str, 10);
        if (!Number.isFinite(val)) return fallback;
        if (val < min) return min;
        if (val > max) return max;
        return val;
    }

    return function (view) {
        var currentConfig = { Llm: {}, External: {}, Rules: [] };
        var serverStatus = { Libraries: [], Users: [], RuleStatuses: [] };
        var editingRuleId = null;
        var isBusy = false;

        function genUniqueId() {
            var existing = {};
            (currentConfig.Rules || []).forEach(function (r) {
                if (r && r.Id) existing[r.Id] = true;
            });
            for (var attempt = 0; attempt < 20; attempt++) {
                var id = '';
                if (window.crypto && window.crypto.getRandomValues) {
                    var arr = new Uint32Array(1);
                    window.crypto.getRandomValues(arr);
                    id = ('00000000' + arr[0].toString(16)).slice(-8);
                } else {
                    id = ('00000000' + Math.floor(Math.random() * 0xffffffff).toString(16)).slice(-8);
                }
                if (!existing[id]) return id;
            }
            return String(Date.now()).slice(-8);
        }

        function createDefaultRule(overrides) {
            return Object.assign({
                Id: genUniqueId(),
                Enabled: true,
                Name: '今日推荐',
                OutputType: 'BoxSet',
                PlaylistUserId: '',
                MediaTypes: 'Both',
                LibraryIds: '',
                LibraryArchetype: 'Auto',
                MinRating: 7.5,
                MinYear: 0,
                MaxYear: 0,
                IncludeGenres: '',
                ExcludeGenres: '',
                IncludeTags: '',
                ExcludeTags: '',
                BoostTags: '',
                ExcludePlayedForUserId: '',
                Count: 30,
                CooldownDays: 20,
                MaxPerLeadPerson: 1,
                SelectionMode: 'SmartTaste',
                ProfileUserId: '',
                CoupleUserIds: '',
                MovieRatioPercent: 50,
                DiversityStrength: 0.35,
                ExplorationPercent: 25,
                UseLlm: false,
                CuratorPrompt: '',
                WriteBoxSetOverview: true,
                EnablePerUserPicks: false,
                EnablePerUserLlm: true,
                EnableRichDimensions: true,
                AllowNostalgiaRewatch: true,
                DedupByWork: true,
                PreferChineseAudio: false
            }, overrides || {});
        }

        function setBusy(busy) {
            isBusy = !!busy;
            if (isBusy) loading.show();
            else loading.hide();
            view.querySelectorAll('button').forEach(function (b) {
                b.disabled = isBusy;
            });
        }

        function ensureDefaults(cfg) {
            if (!cfg.Llm || typeof cfg.Llm !== 'object') cfg.Llm = {};
            if (cfg.Llm.Enabled == null) cfg.Llm.Enabled = false;
            if (!cfg.Llm.ApiBaseUrl) cfg.Llm.ApiBaseUrl = '';
            if (!cfg.Llm.ApiKey) cfg.Llm.ApiKey = '';
            if (!cfg.Llm.Model) cfg.Llm.Model = 'gpt-4o-mini';
            if (!cfg.Llm.ApiStyle) cfg.Llm.ApiStyle = 'auto';
            if (!cfg.Llm.TimeoutSeconds) cfg.Llm.TimeoutSeconds = 90;
            if (!cfg.Llm.RecallMultiplier) cfg.Llm.RecallMultiplier = 3;
            if (cfg.Llm.EnableTools == null) cfg.Llm.EnableTools = true;
            if (cfg.Llm.EnableEmbeddings == null) cfg.Llm.EnableEmbeddings = false;
            if (!cfg.Llm.EmbeddingModel) cfg.Llm.EmbeddingModel = '';

            if (!cfg.External || typeof cfg.External !== 'object') cfg.External = {};
            if (cfg.External.WeatherEnabled == null) cfg.External.WeatherEnabled = false;
            if (!cfg.External.WeatherLocationName) cfg.External.WeatherLocationName = '';
            if (!cfg.External.WeatherLatitude) cfg.External.WeatherLatitude = '';
            if (!cfg.External.WeatherLongitude) cfg.External.WeatherLongitude = '';
            if (!cfg.External.TmdbApiKey) cfg.External.TmdbApiKey = '';
            if (cfg.External.EnableImdbDataset == null) cfg.External.EnableImdbDataset = true;
            if (cfg.External.EnableTheatricalLinks == null) cfg.External.EnableTheatricalLinks = true;
            if (!cfg.External.WatchlistRssUrls) cfg.External.WatchlistRssUrls = '';
            if (cfg.External.DiscoveryBoostTag == null) cfg.External.DiscoveryBoostTag = '智能淘片';
            if (cfg.External.DoubanEnabled == null) cfg.External.DoubanEnabled = false;
            if (!Array.isArray(cfg.External.DoubanUsers)) cfg.External.DoubanUsers = [];
            if (cfg.External.DoubanSyncWatchedToEmby == null) cfg.External.DoubanSyncWatchedToEmby = false;
        }

        function showBanner(msg, isError) {
            var el = view.querySelector('#dpResultBanner');
            if (!msg) {
                el.style.display = 'none';
                el.textContent = '';
                el.classList.remove('dp-banner-err');
                return;
            }
            el.textContent = msg;
            el.classList.toggle('dp-banner-err', !!isError);
            el.style.display = 'block';
        }

        function switchTab(tabName) {
            var panelMap = {
                rules: '#dpPanelRules',
                llm: '#dpPanelLlm',
                external: '#dpPanelExternal'
            };
            view.querySelectorAll('.dp-tab').forEach(function (t) {
                t.classList.toggle('dp-tab-active', t.getAttribute('data-tab') === tabName);
            });
            Object.keys(panelMap).forEach(function (k) {
                var p = view.querySelector(panelMap[k]);
                if (p) p.classList.toggle('dp-panel-active', k === tabName);
            });
            showBanner('');
        }

        function showRulesListView() {
            editingRuleId = null;
            view.querySelector('#dpRuleEditorView').style.display = 'none';
            view.querySelector('#dpRulesListView').style.display = 'block';
        }

        function showRuleEditorView() {
            view.querySelector('#dpRulesListView').style.display = 'none';
            view.querySelector('#dpRuleEditorView').style.display = 'block';
            showBanner('');
        }

        function findRuleIndexById(id) {
            if (!id) return -1;
            var list = currentConfig.Rules || [];
            for (var i = 0; i < list.length; i++) {
                if (list[i] && list[i].Id === id) return i;
            }
            return -1;
        }

        function statusByRuleId(id) {
            var list = serverStatus.RuleStatuses || [];
            for (var i = 0; i < list.length; i++) {
                if (list[i].RuleId === id) return list[i];
            }
            return null;
        }

        function libraryNameMap() {
            var m = {};
            (serverStatus.Libraries || []).forEach(function (l) {
                m[String(l.Id)] = l.Name;
            });
            return m;
        }

        function syncGlobalVisibility() {
            var llmOn = !!view.querySelector('#llmEnabled').checked;
            view.querySelector('#llmDetailsWrap').style.display = llmOn ? 'block' : 'none';
            view.querySelector('#btnTestLlm').style.display = llmOn ? '' : 'none';

            var embOn = llmOn && !!view.querySelector('#llmEnableEmbeddings').checked;
            view.querySelector('#llmEmbeddingModelWrap').style.display = embOn ? 'block' : 'none';

            var weatherOn = !!view.querySelector('#extWeatherEnabled').checked;
            view.querySelector('#extWeatherFields').style.display = weatherOn ? 'grid' : 'none';

            var doubanOn = !!view.querySelector('#extDoubanEnabled').checked;
            view.querySelector('#extDoubanWrap').style.display = doubanOn ? 'block' : 'none';
        }

        function syncRuleEditorVisibility() {
            var outType = view.querySelector('#fOutputType').value || 'BoxSet';
            var mediaType = view.querySelector('#fMediaTypes').value || 'Both';
            var mode = view.querySelector('#fSelectionMode').value || 'SmartTaste';
            var useLlm = !!view.querySelector('#fUseLlm').checked;
            var isVirtualOnly = outType === 'VirtualOnly';
            var perUserCb = view.querySelector('#fEnablePerUser');

            view.querySelector('#fPlaylistUserWrap').style.display = outType === 'Playlist' ? '' : 'none';
            view.querySelector('#fMovieRatioWrap').style.display = mediaType === 'Both' ? '' : 'none';
            view.querySelector('#fSharedScopeCard').style.display = isVirtualOnly ? 'none' : 'block';
            var smartOn = mode === 'SmartTaste';
            view.querySelector('#fProfileUserWrap').style.display = smartOn ? '' : 'none';
            view.querySelector('#fCoupleSectionWrap').style.display = smartOn ? 'block' : 'none';

            // LLM sub-options & global LLM warning
            view.querySelector('#fLlmSubOptions').style.display = useLlm ? 'block' : 'none';
            view.querySelector('#fWriteOverviewWrap').style.display = outType === 'BoxSet' ? 'block' : 'none';
            var globalLlmOn = !!(currentConfig.Llm && currentConfig.Llm.Enabled);
            view.querySelector('#fLlmGlobalWarn').style.display = (useLlm && !globalLlmOn) ? 'block' : 'none';

            // Per-user picks: auto-enabled in VirtualOnly mode
            if (isVirtualOnly) {
                perUserCb.checked = true;
                perUserCb.disabled = true;
                view.querySelector('#fVirtualOnlyHint').style.display = 'block';
            } else {
                perUserCb.disabled = false;
                view.querySelector('#fVirtualOnlyHint').style.display = 'none';
            }
            var perUserOn = isVirtualOnly || !!perUserCb.checked;
            view.querySelector('#fPerUserSubOptions').style.display = perUserOn ? 'block' : 'none';
            view.querySelector('#fSmartOptionsBox').style.display = (smartOn || perUserOn) ? 'block' : 'none';
        }

        function renderGlobalSettings() {
            ensureDefaults(currentConfig);
            var llm = currentConfig.Llm;
            view.querySelector('#llmEnabled').checked = !!llm.Enabled;
            view.querySelector('#llmEnableTools').checked = llm.EnableTools !== false;
            view.querySelector('#llmEnableEmbeddings').checked = !!llm.EnableEmbeddings;
            view.querySelector('#llmBaseUrl').value = llm.ApiBaseUrl || '';
            view.querySelector('#llmApiKey').value = llm.ApiKey || '';
            view.querySelector('#llmModel').value = llm.Model || 'gpt-4o-mini';
            view.querySelector('#llmEmbeddingModel').value = llm.EmbeddingModel || '';
            view.querySelector('#llmApiStyle').value = llm.ApiStyle || 'auto';
            view.querySelector('#llmTimeout').value = llm.TimeoutSeconds || 90;
            view.querySelector('#llmRecallMult').value = llm.RecallMultiplier || 3;

            var ext = currentConfig.External;
            view.querySelector('#extEnableImdb').checked = ext.EnableImdbDataset !== false;
            view.querySelector('#extWeatherEnabled').checked = !!ext.WeatherEnabled;
            view.querySelector('#extEnableTheatrical').checked = ext.EnableTheatricalLinks !== false;
            view.querySelector('#extWeatherLoc').value = ext.WeatherLocationName || '';
            view.querySelector('#extWeatherLat').value = ext.WeatherLatitude || '';
            view.querySelector('#extWeatherLon').value = ext.WeatherLongitude || '';
            view.querySelector('#extTmdbKey').value = ext.TmdbApiKey || '';
            view.querySelector('#extWatchlistRss').value = ext.WatchlistRssUrls || '';
            view.querySelector('#extDiscoveryBoostTag').value = ext.DiscoveryBoostTag != null ? ext.DiscoveryBoostTag : '智能淘片';
            view.querySelector('#extDoubanEnabled').checked = !!ext.DoubanEnabled;
            view.querySelector('#extDoubanSyncWatched').checked = !!ext.DoubanSyncWatchedToEmby;
            renderDoubanRows(ext.DoubanUsers || []);

            syncGlobalVisibility();
        }

        function renderDoubanRows(rows) {
            var container = view.querySelector('#extDoubanRows');
            if (!container) return;
            var users = serverStatus.Users || [];
            container.innerHTML = '';
            (rows || []).forEach(function (item) {
                appendDoubanRow(item || {});
            });
            if (!rows || !rows.length) {
                container.innerHTML = '<div class="dp-muted">尚未添加成员映射，点击上方「+ 添加成员」或「批量粘贴 / 复制文本」快速配置。</div>';
            }
        }

        function appendDoubanRow(item) {
            var container = view.querySelector('#extDoubanRows');
            if (!container) return;
            if (!container.querySelector('.dp-map-row')) {
                container.innerHTML = '';
            }
            var users = serverStatus.Users || [];
            var row = document.createElement('div');
            row.className = 'dp-map-row';

            var sel = document.createElement('select');
            sel.className = 'dp-map-user';
            var emptyOpt = document.createElement('option');
            emptyOpt.value = '';
            emptyOpt.textContent = '选择 Emby 用户...';
            sel.appendChild(emptyOpt);
            var targetUid = normUid(item.EmbyUserId);
            var matchedUser = false;
            users.forEach(function (u) {
                var opt = document.createElement('option');
                opt.value = u.Id;
                opt.textContent = u.Name;
                if (targetUid && normUid(u.Id) === targetUid) {
                    opt.selected = true;
                    matchedUser = true;
                }
                sel.appendChild(opt);
            });
            if (item.EmbyUserId && !matchedUser) {
                var fallbackOpt = document.createElement('option');
                fallbackOpt.value = item.EmbyUserId;
                fallbackOpt.textContent = '已保存用户 (' + item.EmbyUserId + ')';
                fallbackOpt.selected = true;
                sel.appendChild(fallbackOpt);
            }

            var input = document.createElement('input');
            input.type = 'text';
            input.className = 'dp-map-did';
            input.placeholder = '豆瓣 ID 或主页链接（如 alice_db）';
            input.value = item.DoubanId || '';

            var nick = document.createElement('span');
            nick.className = 'dp-map-nick';
            nick.textContent = item.DoubanNickname || '';
            input.addEventListener('input', function () {
                nick.textContent = '';
            });

            var btnVerify = document.createElement('button');
            btnVerify.type = 'button';
            btnVerify.className = 'dp-preset-btn';
            btnVerify.textContent = '校验';
            btnVerify.addEventListener('click', function () {
                var raw = (input.value || '').trim();
                if (!raw) {
                    toast('请先填写豆瓣 ID 或主页链接');
                    return;
                }
                btnVerify.disabled = true;
                btnVerify.textContent = '校验中...';
                ApiClient.ajax({
                    type: 'POST',
                    url: ApiClient.getUrl('DailyPicks/VerifyDouban'),
                    data: JSON.stringify({ DoubanId: raw }),
                    contentType: 'application/json',
                    dataType: 'json'
                }).then(function (resp) {
                    btnVerify.disabled = false;
                    btnVerify.textContent = '校验';
                    if (resp && resp.Success) {
                        input.value = resp.DoubanId || raw;
                        nick.textContent = resp.Nickname || '';
                        nick.style.color = '#67d65e';
                        toast('校验成功：' + (resp.Nickname || resp.DoubanId) + '（看过 ' + (resp.DoneTotal || 0) + '，想看 ' + (resp.WishTotal || 0) + '）');
                    } else {
                        nick.textContent = '无效';
                        nick.style.color = '#ef6c6c';
                        toast('校验失败：' + (resp && resp.Error ? resp.Error : '未知错误'));
                    }
                }).catch(function (err) {
                    btnVerify.disabled = false;
                    btnVerify.textContent = '校验';
                    toast('校验请求失败：' + (err && err.message ? err.message : err));
                });
            });

            var btnDel = document.createElement('button');
            btnDel.type = 'button';
            btnDel.className = 'dp-preset-btn';
            btnDel.style.color = '#ef6c6c';
            btnDel.textContent = '删除';
            btnDel.addEventListener('click', function () {
                row.remove();
                if (!container.querySelector('.dp-map-row')) {
                    container.innerHTML = '<div class="dp-muted">尚未添加成员映射，点击上方「+ 添加成员」或「批量粘贴 / 复制文本」快速配置。</div>';
                }
            });

            row.appendChild(sel);
            row.appendChild(input);
            row.appendChild(nick);
            row.appendChild(btnVerify);
            row.appendChild(btnDel);
            container.appendChild(row);
        }

        function readDoubanRowsFromDom() {
            var rows = [];
            var seen = {};
            view.querySelectorAll('#extDoubanRows .dp-map-row').forEach(function (row) {
                var uid = (row.querySelector('.dp-map-user').value || '').trim();
                var did = (row.querySelector('.dp-map-did').value || '').trim();
                var nickEl = row.querySelector('.dp-map-nick');
                var nick = nickEl ? (nickEl.textContent || '').trim() : '';
                if (nick === '无效') nick = '';
                if (!uid || !did) return;
                var key = normUid(uid);
                if (seen[key]) return;
                seen[key] = true;
                rows.push({ EmbyUserId: uid, DoubanId: did, DoubanNickname: nick });
            });
            return rows;
        }

        function formatDoubanRowsAsText(rows) {
            var nameByUid = {};
            (serverStatus.Users || []).forEach(function (u) {
                nameByUid[normUid(u.Id)] = u.Name;
            });
            return (rows || []).map(function (r) {
                var uname = nameByUid[normUid(r.EmbyUserId)] || r.EmbyUserId;
                return uname + '=' + r.DoubanId;
            }).join('\n');
        }

        function importDoubanText(text) {
            var uidByName = {};
            var uidByNorm = {};
            (serverStatus.Users || []).forEach(function (u) {
                uidByName[String(u.Name || '').trim().toLowerCase()] = u.Id;
                uidByNorm[normUid(u.Id)] = u.Id;
            });
            var existingNick = {};
            readDoubanRowsFromDom().forEach(function (r) {
                existingNick[String(r.DoubanId || '').toLowerCase()] = r.DoubanNickname || '';
            });
            var parsed = [];
            var unmatched = [];
            String(text || '').split(/\r?\n/).forEach(function (line) {
                var clean = line.trim();
                if (!clean || clean.indexOf('#') === 0) return;
                var m = clean.match(/^([^=：:,]+?)\s*[=：:,]\s*(.+)$/);
                if (!m) return;
                var left = m[1].trim();
                var right = m[2].trim();
                if (!left || !right) return;
                var uid = uidByName[left.toLowerCase()] || uidByNorm[normUid(left)] || '';
                if (!uid) {
                    unmatched.push(left);
                    return;
                }
                parsed.push({
                    EmbyUserId: uid,
                    DoubanId: right,
                    DoubanNickname: existingNick[right.toLowerCase()] || ''
                });
            });
            if (parsed.length) {
                renderDoubanRows(parsed);
            }
            if (unmatched.length) {
                toast('已导入 ' + parsed.length + ' 条；未匹配到 Emby 用户：' + unmatched.join('、'));
            } else {
                toast('已导入 ' + parsed.length + ' 条成员映射，记得点底部「保存设置」');
            }
        }

        function readLlmSettingsFromDom() {
            return Object.assign({}, currentConfig.Llm || {}, {
                Enabled: !!view.querySelector('#llmEnabled').checked,
                EnableTools: !!view.querySelector('#llmEnableTools').checked,
                EnableEmbeddings: !!view.querySelector('#llmEnableEmbeddings').checked,
                ApiBaseUrl: (view.querySelector('#llmBaseUrl').value || '').trim(),
                ApiKey: (view.querySelector('#llmApiKey').value || '').trim(),
                Model: (view.querySelector('#llmModel').value || 'gpt-4o-mini').trim(),
                EmbeddingModel: (view.querySelector('#llmEmbeddingModel').value || '').trim(),
                ApiStyle: view.querySelector('#llmApiStyle').value || 'auto',
                TimeoutSeconds: parseBoundedNumber(view.querySelector('#llmTimeout').value, 90, 15, 180, false),
                RecallMultiplier: parseBoundedNumber(view.querySelector('#llmRecallMult').value, 3, 2, 4, false)
            });
        }

        function readExternalSettingsFromDom() {
            return Object.assign({}, currentConfig.External || {}, {
                EnableImdbDataset: !!view.querySelector('#extEnableImdb').checked,
                WeatherEnabled: !!view.querySelector('#extWeatherEnabled').checked,
                EnableTheatricalLinks: !!view.querySelector('#extEnableTheatrical').checked,
                WeatherLocationName: (view.querySelector('#extWeatherLoc').value || '').trim(),
                WeatherLatitude: (view.querySelector('#extWeatherLat').value || '').trim(),
                WeatherLongitude: (view.querySelector('#extWeatherLon').value || '').trim(),
                TmdbApiKey: (view.querySelector('#extTmdbKey').value || '').trim(),
                WatchlistRssUrls: (view.querySelector('#extWatchlistRss').value || '').trim(),
                DiscoveryBoostTag: (view.querySelector('#extDiscoveryBoostTag').value || '').trim(),
                DoubanEnabled: !!view.querySelector('#extDoubanEnabled').checked,
                DoubanUsers: readDoubanRowsFromDom(),
                DoubanSyncWatchedToEmby: !!view.querySelector('#extDoubanSyncWatched').checked
            });
        }

        function populateUserSelects() {
            var users = serverStatus.Users || [];
            var exclSel = view.querySelector('#fExcludePlayedUser');
            var plSel = view.querySelector('#fPlaylistUser');
            var profSel = view.querySelector('#fProfileUser');

            exclSel.innerHTML = '<option value="">不按观看状态过滤（多用户共享）</option>';
            plSel.innerHTML = '<option value="">自动使用默认管理员</option>';
            profSel.innerHTML = '<option value="">全站所有用户（默认）</option>';

            users.forEach(function (u) {
                var o1 = document.createElement('option');
                o1.value = u.Id;
                o1.textContent = u.Name;
                exclSel.appendChild(o1);

                var o2 = document.createElement('option');
                o2.value = u.Id;
                o2.textContent = u.Name;
                plSel.appendChild(o2);

                var o3 = document.createElement('option');
                o3.value = u.Id;
                o3.textContent = '仅按用户「' + u.Name + '」的记录推荐';
                profSel.appendChild(o3);
            });
        }

        function renderLibraryCheckboxes(selectedCsv) {
            var box = view.querySelector('#fLibrariesBox');
            var selected = {};
            parseCsv(selectedCsv).forEach(function (id) { selected[id] = true; });
            var libs = serverStatus.Libraries || [];
            if (!libs.length) {
                box.innerHTML = '<span class="dp-muted">未读取到媒体库列表（默认扫描全部库）</span>';
                return;
            }
            box.innerHTML = libs.map(function (l) {
                var checked = selected[String(l.Id)] ? ' checked="checked"' : '';
                var typeTag = l.CollectionType ? ' (' + escapeHtml(l.CollectionType) + ')' : '';
                return '<label class="checkboxContainer" style="margin:0;">' +
                    '<input is="emby-checkbox" type="checkbox" class="dp-lib-cb" value="' + escapeHtml(l.Id) + '"' + checked + ' />' +
                    '<span>' + escapeHtml(l.Name) + typeTag + '</span>' +
                    '</label>';
            }).join('');
        }

        function renderCoupleUserCheckboxes(selectedCsv) {
            var box = view.querySelector('#fCoupleUsersBox');
            if (!box) return;
            var selected = {};
            parseCsv(selectedCsv).forEach(function (id) {
                var n = normUid(id);
                if (n) selected[n] = true;
            });
            var users = serverStatus.Users || [];
            if (!users.length) {
                box.innerHTML = '<span class="dp-muted">未读取到用户列表</span>';
                return;
            }
            box.innerHTML = users.map(function (u) {
                var checked = selected[normUid(u.Id)] ? ' checked="checked"' : '';
                return '<label class="checkboxContainer" style="margin:0;">' +
                    '<input is="emby-checkbox" type="checkbox" class="dp-couple-cb" value="' + escapeHtml(u.Id) + '"' + checked + ' />' +
                    '<span>' + escapeHtml(u.Name) + '</span>' +
                    '</label>';
            }).join('');
        }

        function persistConfig(successToast) {
            setBusy(true);
            return ApiClient.updatePluginConfiguration(PLUGIN_ID, currentConfig).then(function (res) {
                setBusy(false);
                if (successToast) {
                    toast(successToast);
                } else {
                    Dashboard.processPluginConfigurationUpdateResult(res);
                }
                return true;
            }).catch(function (err) {
                setBusy(false);
                toast('保存失败: ' + (err && err.message ? err.message : err));
                throw err;
            });
        }

        function renderRulesList() {
            var rules = currentConfig.Rules || [];
            var listEl = view.querySelector('#dpRulesList');
            var emptyEl = view.querySelector('#dpEmptyHint');
            var libMap = libraryNameMap();

            if (!rules.length) {
                listEl.innerHTML = '';
                emptyEl.style.display = 'block';
                return;
            }
            emptyEl.style.display = 'none';

            listEl.innerHTML = rules.map(function (r) {
                var st = statusByRuleId(r.Id);
                var libIds = parseCsv(r.LibraryIds);
                var libNames = libIds.length
                    ? libIds.map(function (id) { return libMap[id] || ('#' + id); }).join(', ')
                    : '全部媒体库';
                var mediaLabel = r.MediaTypes === 'Series' ? '剧集' : (r.MediaTypes === 'Both' ? '影剧混合' : '电影');
                var outLabel = r.OutputType === 'Playlist' ? '个人播放列表' : (r.OutputType === 'VirtualOnly' ? '仅首页为你推荐' : '公共合集');
                var perUserEnabled = r.OutputType === 'VirtualOnly' || !!r.EnablePerUserPicks;
                var perUserNum = st ? (Number(st.PerUserCount) || 0) : 0;
                var perUserBadge = perUserEnabled
                    ? ('<span class="dp-badge">为你推荐' + (perUserNum > 0 ? (' · ' + escapeHtml(perUserNum) + '人独立') : ' · 已开启') + '</span>')
                    : '';
                var syncHint = (r.OutputType !== 'VirtualOnly' && perUserEnabled)
                    ? ' ｜ 点“换一批”同步更新公共合集与所有人的「为你推荐」'
                    : '';
                var lastInfo = st && st.LastDate
                    ? ('上次刷新: ' + st.LastDate + '（当前 ' + (Number(st.CurrentCount) || 0) + ' 部 / 冷却 ' + (Number(st.CooldownTrackedCount) || 0) + ' 部）' + syncHint)
                    : ('尚未刷新' + syncHint);

                var modeMap = { SmartTaste: '智能口味', Balanced: '均衡随机', TopRated: '高分优先', Random: '纯随机' };
                var archMap = { Cinema: '普通影剧库', Anime: '动漫番剧库', Documentary: '纪录片库', '4KShowcase': '4K试机库', AdultCollector: '个人收藏库' };
                var details = [];
                details.push((modeMap[r.SelectionMode] || '智能口味') + (r.UseLlm ? ' + AI' : ''));
                if (Number(r.MinRating) > 0) details.push('评分≥' + r.MinRating);
                if (r.MediaTypes === 'Both' && Number(r.MovieRatioPercent) > 0) details.push('电影' + r.MovieRatioPercent + '%');
                if (r.LibraryArchetype && r.LibraryArchetype !== 'Auto') details.push(archMap[r.LibraryArchetype] || r.LibraryArchetype);

                var themeBlock = (st && st.LastTheme)
                    ? ('<div class="dp-rule-theme">今日主题「' + escapeHtml(st.LastTheme) + '」' +
                        (st.LastEditorial ? (' — ' + escapeHtml(st.LastEditorial.slice(0, 88)) + (st.LastEditorial.length > 88 ? '…' : '')) : '') +
                        '</div>')
                    : '';

                return '<div class="dp-rule-row' + (r.Enabled ? '' : ' dp-disabled') + '" data-rule-id="' + escapeHtml(r.Id) + '">' +
                    '<div class="dp-rule-info">' +
                        '<div class="dp-rule-title">' +
                            '<span>' + escapeHtml(r.Name) + '</span>' +
                            '<span class="dp-badge ' + (r.Enabled ? '' : 'dp-badge-muted') + '">' + (r.Enabled ? '已启用' : '已停用') + '</span>' +
                            '<span class="dp-badge dp-badge-blue">' + escapeHtml(outLabel) + '</span>' +
                            perUserBadge +
                            '<span class="dp-badge dp-badge-muted">' + escapeHtml(mediaLabel + ' · ' + r.Count + '部 · 冷却' + r.CooldownDays + '天') + '</span>' +
                        '</div>' +
                        '<div class="dp-rule-meta">' +
                            escapeHtml(libNames) + ' ｜ ' + escapeHtml(details.join(' · ')) + '<br/>' + escapeHtml(lastInfo) +
                        '</div>' +
                        themeBlock +
                    '</div>' +
                    '<div class="dp-actions">' +
                        '<button is="emby-button" type="button" class="raised dp-btn-inline dp-btn-edit" data-rule-id="' + escapeHtml(r.Id) + '">编辑</button>' +
                        '<button is="emby-button" type="button" class="raised dp-btn-inline dp-btn-rotate" data-rule-id="' + escapeHtml(r.Id) + '">换一批</button>' +
                        '<button is="emby-button" type="button" class="raised dp-btn-danger dp-btn-del" data-rule-id="' + escapeHtml(r.Id) + '">删除</button>' +
                    '</div>' +
                '</div>';
            }).join('');

            listEl.querySelectorAll('.dp-btn-edit').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    if (isBusy) return;
                    openRuleEditor(btn.getAttribute('data-rule-id'));
                });
            });

            listEl.querySelectorAll('.dp-btn-rotate').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    if (isBusy) return;
                    var rid = btn.getAttribute('data-rule-id');
                    if (rid) triggerRun(rid, true);
                });
            });

            listEl.querySelectorAll('.dp-btn-del').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    if (isBusy) return;
                    var rid = btn.getAttribute('data-rule-id');
                    var idx = findRuleIndexById(rid);
                    if (idx < 0) return;
                    var name = currentConfig.Rules[idx].Name || rid;
                    if (!window.confirm('确定删除规则「' + name + '」吗？')) return;

                    var snapshot = currentConfig.Rules.slice();
                    currentConfig.Rules.splice(idx, 1);
                    persistConfig('已删除规则「' + name + '」').then(function () {
                        renderRulesList();
                    }).catch(function () {
                        currentConfig.Rules = snapshot;
                        renderRulesList();
                    });
                });
            });
        }

        function fillEditorFields(r) {
            view.querySelector('#fName').value = r.Name || '';
            view.querySelector('#fOutputType').value = r.OutputType || 'BoxSet';
            view.querySelector('#fMediaTypes').value = r.MediaTypes || 'Both';
            view.querySelector('#fSelectionMode').value = r.SelectionMode || 'SmartTaste';
            view.querySelector('#fLibraryArchetype').value = r.LibraryArchetype || 'Auto';
            view.querySelector('#fCount').value = r.Count != null ? r.Count : 30;
            view.querySelector('#fCooldownDays').value = r.CooldownDays != null ? r.CooldownDays : 20;
            view.querySelector('#fMinRating').value = r.MinRating != null ? r.MinRating : 7.5;
            view.querySelector('#fMaxPerLead').value = r.MaxPerLeadPerson != null ? r.MaxPerLeadPerson : 1;
            view.querySelector('#fMinYear').value = r.MinYear != null ? r.MinYear : 0;
            view.querySelector('#fMaxYear').value = r.MaxYear != null ? r.MaxYear : 0;
            view.querySelector('#fIncludeGenres').value = r.IncludeGenres || '';
            view.querySelector('#fExcludeGenres').value = r.ExcludeGenres || '';
            view.querySelector('#fIncludeTags').value = r.IncludeTags || '';
            view.querySelector('#fExcludeTags').value = r.ExcludeTags || '';
            view.querySelector('#fBoostTags').value = r.BoostTags || '';
            view.querySelector('#fExcludePlayedUser').value = r.ExcludePlayedForUserId || '';
            view.querySelector('#fPlaylistUser').value = r.PlaylistUserId || '';
            view.querySelector('#fProfileUser').value = r.ProfileUserId || '';
            view.querySelector('#fMovieRatio').value = r.MovieRatioPercent != null ? r.MovieRatioPercent : 50;
            view.querySelector('#fDiversity').value = r.DiversityStrength != null ? r.DiversityStrength : 0.35;
            view.querySelector('#fExplorePct').value = r.ExplorationPercent != null ? r.ExplorationPercent : 25;
            view.querySelector('#fUseLlm').checked = !!r.UseLlm;
            view.querySelector('#fWriteOverview').checked = r.WriteBoxSetOverview !== false;
            view.querySelector('#fCuratorPrompt').value = r.CuratorPrompt || '';
            view.querySelector('#fEnablePerUser').checked = !!r.EnablePerUserPicks;
            view.querySelector('#fEnablePerUserLlm').checked = r.EnablePerUserLlm !== false;
            view.querySelector('#fEnableRichDims').checked = r.EnableRichDimensions !== false;
            view.querySelector('#fAllowRewatch').checked = r.AllowNostalgiaRewatch !== false;
            view.querySelector('#fEnabled').checked = r.Enabled !== false;
            view.querySelector('#fDedupByWork').checked = r.DedupByWork !== false;
            view.querySelector('#fPreferChineseAudio').checked = !!r.PreferChineseAudio;

            renderLibraryCheckboxes(r.LibraryIds || '');
            renderCoupleUserCheckboxes(r.CoupleUserIds || '');
            syncRuleEditorVisibility();

            // Auto-expand collapsible sections only when non-default values are already configured
            var hasFilters = !!(Number(r.MinYear) > 0 || Number(r.MaxYear) > 0 ||
                r.IncludeGenres || r.ExcludeGenres || r.IncludeTags || r.ExcludeTags ||
                r.BoostTags || r.ExcludePlayedForUserId);
            var hasAdvanced = !!((r.SelectionMode && r.SelectionMode !== 'SmartTaste') ||
                (r.LibraryArchetype && r.LibraryArchetype !== 'Auto') ||
                r.ProfileUserId || r.CoupleUserIds ||
                r.EnableRichDimensions === false || r.AllowNostalgiaRewatch === false || r.DedupByWork === false);

            view.querySelector('#dpFiltersDetails').open = hasFilters;
            view.querySelector('#dpAdvancedDetails').open = hasAdvanced;
        }

        function openRuleEditor(ruleId) {
            var existingIdx = ruleId ? findRuleIndexById(ruleId) : -1;
            var isNew = existingIdx < 0;
            var r = isNew ? createDefaultRule() : currentConfig.Rules[existingIdx];
            editingRuleId = isNew ? null : r.Id;

            view.querySelector('#dpEditorTitle').textContent = isNew ? '新建规则' : ('编辑规则：' + r.Name);
            view.querySelector('#dpNewPresetsBar').style.display = isNew ? 'flex' : 'none';
            fillEditorFields(r);
            showRuleEditorView();
            window.scrollTo({ top: 0, behavior: 'smooth' });
        }

        function readRuleFromEditor() {
            var name = (view.querySelector('#fName').value || '').trim();
            if (!name) {
                toast('请填写规则 / 目标合集名称');
                return null;
            }
            var minYear = parseBoundedNumber(view.querySelector('#fMinYear').value, 0, 0, 2100, false);
            var maxYear = parseBoundedNumber(view.querySelector('#fMaxYear').value, 0, 0, 2100, false);
            if (minYear > 0 && maxYear > 0 && minYear > maxYear) {
                toast('最早年份不能大于最晚年份');
                return null;
            }

            var selectedLibs = [];
            view.querySelectorAll('.dp-lib-cb').forEach(function (cb) {
                if (cb.checked) selectedLibs.push(cb.value);
            });

            var selectedCouple = [];
            view.querySelectorAll('.dp-couple-cb').forEach(function (cb) {
                if (cb.checked) selectedCouple.push(cb.value);
            });

            var existingIdx = editingRuleId ? findRuleIndexById(editingRuleId) : -1;
            var baseRule = existingIdx >= 0 ? currentConfig.Rules[existingIdx] : createDefaultRule();
            var outType = view.querySelector('#fOutputType').value || 'BoxSet';

            return Object.assign({}, baseRule, {
                Id: (existingIdx >= 0 && baseRule.Id) ? baseRule.Id : genUniqueId(),
                Enabled: !!view.querySelector('#fEnabled').checked,
                Name: name,
                OutputType: outType,
                PlaylistUserId: view.querySelector('#fPlaylistUser').value || '',
                MediaTypes: view.querySelector('#fMediaTypes').value || 'Both',
                LibraryIds: selectedLibs.join(','),
                LibraryArchetype: view.querySelector('#fLibraryArchetype').value || 'Auto',
                MinRating: parseBoundedNumber(view.querySelector('#fMinRating').value, 7.5, 0, 10, true),
                MinYear: minYear,
                MaxYear: maxYear,
                IncludeGenres: (view.querySelector('#fIncludeGenres').value || '').trim(),
                ExcludeGenres: (view.querySelector('#fExcludeGenres').value || '').trim(),
                IncludeTags: (view.querySelector('#fIncludeTags').value || '').trim(),
                ExcludeTags: (view.querySelector('#fExcludeTags').value || '').trim(),
                BoostTags: (view.querySelector('#fBoostTags').value || '').trim(),
                ExcludePlayedForUserId: view.querySelector('#fExcludePlayedUser').value || '',
                Count: parseBoundedNumber(view.querySelector('#fCount').value, 30, 1, 500, false),
                CooldownDays: parseBoundedNumber(view.querySelector('#fCooldownDays').value, 20, 0, 365, false),
                MaxPerLeadPerson: parseBoundedNumber(view.querySelector('#fMaxPerLead').value, 1, 0, 50, false),
                SelectionMode: view.querySelector('#fSelectionMode').value || 'SmartTaste',
                ProfileUserId: view.querySelector('#fProfileUser').value || '',
                CoupleUserIds: selectedCouple.join(','),
                MovieRatioPercent: parseBoundedNumber(view.querySelector('#fMovieRatio').value, 50, 0, 100, false),
                DiversityStrength: parseBoundedNumber(view.querySelector('#fDiversity').value, 0.35, 0, 0.8, true),
                ExplorationPercent: parseBoundedNumber(view.querySelector('#fExplorePct').value, 25, 0, 60, false),
                UseLlm: !!view.querySelector('#fUseLlm').checked,
                WriteBoxSetOverview: !!view.querySelector('#fWriteOverview').checked,
                CuratorPrompt: (view.querySelector('#fCuratorPrompt').value || '').trim(),
                EnablePerUserPicks: outType === 'VirtualOnly' ? true : !!view.querySelector('#fEnablePerUser').checked,
                EnablePerUserLlm: !!view.querySelector('#fEnablePerUserLlm').checked,
                EnableRichDimensions: !!view.querySelector('#fEnableRichDims').checked,
                AllowNostalgiaRewatch: !!view.querySelector('#fAllowRewatch').checked,
                DedupByWork: !!view.querySelector('#fDedupByWork').checked,
                PreferChineseAudio: !!view.querySelector('#fPreferChineseAudio').checked
            });
        }

        function loadAll() {
            showRulesListView();
            setBusy(true);
            return Promise.all([
                ApiClient.getPluginConfiguration(PLUGIN_ID),
                ApiClient.getJSON(ApiClient.getUrl('DailyPicks/Status')).catch(function () {
                    return { Libraries: [], Users: [], RuleStatuses: [] };
                })
            ]).then(function (arr) {
                currentConfig = arr[0] || { Llm: {}, External: {}, Rules: [] };
                if (!Array.isArray(currentConfig.Rules)) currentConfig.Rules = [];
                ensureDefaults(currentConfig);
                serverStatus = arr[1] || { Libraries: [], Users: [], RuleStatuses: [] };
                populateUserSelects();
                renderGlobalSettings();
                renderRulesList();
                setBusy(false);
            }).catch(function (err) {
                setBusy(false);
                toast('加载配置失败: ' + (err && err.message ? err.message : err));
            });
        }

        function testLlmConnection() {
            if (isBusy) return;
            var llm = readLlmSettingsFromDom();
            if (!llm.ApiBaseUrl) {
                toast('请先填写 API Base URL');
                return;
            }
            setBusy(true);
            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('DailyPicks/TestLlm'),
                data: JSON.stringify({
                    ApiBaseUrl: llm.ApiBaseUrl,
                    ApiKey: llm.ApiKey,
                    Model: llm.Model,
                    ApiStyle: llm.ApiStyle,
                    TimeoutSeconds: Math.min(llm.TimeoutSeconds || 25, 30)
                }),
                contentType: 'application/json',
                dataType: 'json'
            }).then(function (resp) {
                setBusy(false);
                if (resp && resp.Success) {
                    showBanner('LLM 连接成功\n接口: ' + resp.EndpointUsed + '\n回复: ' + resp.Reply, false);
                    toast('LLM 连接成功');
                } else {
                    showBanner('LLM 连接失败：' + (resp && resp.Error ? resp.Error : '未知错误'), true);
                    toast('LLM 连接失败');
                }
            }).catch(function (err) {
                setBusy(false);
                toast('测试请求失败: ' + (err && err.message ? err.message : err));
            });
        }

        function testExternalSignals() {
            if (isBusy) return;
            var ext = readExternalSettingsFromDom();
            if (!ext.WeatherEnabled) {
                ext.WeatherLatitude = '';
                ext.WeatherLongitude = '';
            }
            setBusy(true);
            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('DailyPicks/TestExternal'),
                data: JSON.stringify(ext),
                contentType: 'application/json',
                dataType: 'json'
            }).then(function (resp) {
                setBusy(false);
                var lines = [];
                var hasErr = false;
                if (resp && resp.WeatherConfigured) {
                    if (resp.WeatherSuccess) lines.push('天气正常：' + resp.WeatherSummary);
                    else { hasErr = true; lines.push('天气失败：' + (resp.WeatherError || '未知错误')); }
                } else {
                    lines.push('天气：未启用');
                }
                if (resp && resp.TmdbConfigured) {
                    if (resp.TmdbSuccess) lines.push('TMDB 正常：热播 ' + (resp.TmdbTrendingCount || 0) + ' 部，院线联动 ' + (resp.TmdbTheatricalCount || 0) + ' 部');
                    else { hasErr = true; lines.push('TMDB 失败：' + (resp.TmdbError || '未知错误')); }
                } else {
                    lines.push('TMDB：未填写 API Key');
                }
                if (resp && resp.WatchlistConfigured) {
                    if (resp.WatchlistSuccess) lines.push('想看 RSS 正常：解析到 ' + (resp.WatchlistItemCount || 0) + ' 条');
                    else { hasErr = true; lines.push('想看 RSS 失败：' + (resp.WatchlistError || '未知错误')); }
                }
                showBanner(lines.join('\n'), hasErr);
                toast('联网数据测试完成');
            }).catch(function (err) {
                setBusy(false);
                toast('检测请求失败: ' + (err && err.message ? err.message : err));
            });
        }

        function triggerRun(ruleId, forceRotate) {
            setBusy(true);
            return ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('DailyPicks/Run'),
                data: JSON.stringify({
                    RuleId: ruleId || '',
                    ForceRotate: !!forceRotate
                }),
                contentType: 'application/json',
                dataType: 'json'
            }).then(function (resp) {
                setBusy(false);
                var results = (resp && resp.Results) || [];
                if (!results.length) {
                    showBanner('没有可执行的已启用规则。', false);
                } else {
                    var lines = results.map(function (r) {
                        var idPart = r.TargetId ? (' [' + r.OutputType + ' ID=' + r.TargetId + ']') : '';
                        return r.RuleName + idPart + '：' + r.Message;
                    });
                    showBanner(lines.join('\n'), false);
                }
                toast('同步完成');
                return loadAll();
            }).catch(function (err) {
                setBusy(false);
                toast('执行失败: ' + (err && err.message ? err.message : err));
            });
        }

        // Tab switching
        view.querySelectorAll('.dp-tab').forEach(function (tabBtn) {
            tabBtn.addEventListener('click', function () {
                if (isBusy) return;
                var target = tabBtn.getAttribute('data-tab');
                if (target === 'rules') showRulesListView();
                switchTab(target);
            });
        });

        // Conditional visibility bindings
        view.querySelector('#llmEnabled').addEventListener('change', syncGlobalVisibility);
        view.querySelector('#llmEnableEmbeddings').addEventListener('change', syncGlobalVisibility);
        view.querySelector('#extWeatherEnabled').addEventListener('change', syncGlobalVisibility);
        view.querySelector('#extDoubanEnabled').addEventListener('change', syncGlobalVisibility);

        view.querySelector('#btnAddDoubanRow').addEventListener('click', function () {
            if (!isBusy) appendDoubanRow({});
        });
        view.querySelector('#btnToggleDoubanBatch').addEventListener('click', function () {
            var wrap = view.querySelector('#extDoubanBatchWrap');
            var showing = wrap.style.display !== 'none';
            if (!showing) {
                view.querySelector('#extDoubanBatchText').value = formatDoubanRowsAsText(readDoubanRowsFromDom());
            }
            wrap.style.display = showing ? 'none' : 'block';
        });
        view.querySelector('#btnApplyDoubanBatch').addEventListener('click', function () {
            importDoubanText(view.querySelector('#extDoubanBatchText').value);
        });
        view.querySelector('#btnCopyDoubanBatch').addEventListener('click', function () {
            var txt = formatDoubanRowsAsText(readDoubanRowsFromDom());
            view.querySelector('#extDoubanBatchText').value = txt;
            if (navigator.clipboard && navigator.clipboard.writeText) {
                navigator.clipboard.writeText(txt).then(function () {
                    toast('已复制映射文本');
                }).catch(function () {
                    toast('已生成文本，请手动复制');
                });
            } else {
                toast('已生成文本，请手动复制');
            }
        });

        view.querySelector('#fOutputType').addEventListener('change', syncRuleEditorVisibility);
        view.querySelector('#fMediaTypes').addEventListener('change', syncRuleEditorVisibility);
        view.querySelector('#fSelectionMode').addEventListener('change', syncRuleEditorVisibility);
        view.querySelector('#fUseLlm').addEventListener('change', syncRuleEditorVisibility);
        view.querySelector('#fEnablePerUser').addEventListener('change', syncRuleEditorVisibility);

        // Rules list actions
        view.querySelector('#btnNewRule').addEventListener('click', function () {
            if (!isBusy) openRuleEditor(null);
        });
        view.querySelector('#btnEmptyNewRule').addEventListener('click', function () {
            if (!isBusy) openRuleEditor(null);
        });
        view.querySelector('#btnRunAll').addEventListener('click', function () {
            if (!isBusy) triggerRun('', false);
        });
        view.querySelector('#btnForceAll').addEventListener('click', function () {
            if (!isBusy) triggerRun('', true);
        });

        // Quick-fill templates inside new rule editor
        view.querySelectorAll('.dp-preset-btn').forEach(function (btn) {
            btn.addEventListener('click', function () {
                if (isBusy) return;
                var p = btn.getAttribute('data-preset');
                if (p === 'mixed') fillEditorFields(createDefaultRule({ Name: '今日推荐', MediaTypes: 'Both', Count: 30, CooldownDays: 20 }));
                else if (p === 'movie') fillEditorFields(createDefaultRule({ Name: '每日电影精选', MediaTypes: 'Movie', Count: 30, CooldownDays: 30 }));
                else if (p === 'series') fillEditorFields(createDefaultRule({ Name: '每日剧集精选', MediaTypes: 'Series', Count: 20, CooldownDays: 30, MaxPerLeadPerson: 2 }));
            });
        });

        // Rule editor save & cancel
        view.querySelector('#btnBackToList').addEventListener('click', function () {
            if (!isBusy) showRulesListView();
        });
        view.querySelector('#btnCancelEdit').addEventListener('click', function () {
            if (!isBusy) showRulesListView();
        });
        view.querySelector('#btnSaveRule').addEventListener('click', function () {
            if (isBusy) return;
            var rule = readRuleFromEditor();
            if (!rule) return;
            var snapshot = currentConfig.Rules.slice();
            var idx = editingRuleId ? findRuleIndexById(editingRuleId) : -1;
            if (idx >= 0) currentConfig.Rules[idx] = rule;
            else currentConfig.Rules.push(rule);

            persistConfig('规则已保存').then(function () {
                showRulesListView();
                renderRulesList();
            }).catch(function () {
                currentConfig.Rules = snapshot;
            });
        });

        // Global LLM tab actions
        view.querySelector('#btnSaveLlm').addEventListener('click', function () {
            if (isBusy) return;
            var snapshot = currentConfig.Llm;
            currentConfig.Llm = readLlmSettingsFromDom();
            persistConfig('AI 设置已保存').catch(function () {
                currentConfig.Llm = snapshot;
            });
        });
        view.querySelector('#btnTestLlm').addEventListener('click', testLlmConnection);

        // Global External tab actions
        view.querySelector('#btnSaveExternal').addEventListener('click', function () {
            if (isBusy) return;
            var snapshot = currentConfig.External;
            currentConfig.External = readExternalSettingsFromDom();
            persistConfig('联网数据设置已保存').catch(function () {
                currentConfig.External = snapshot;
            });
        });
        view.querySelector('#btnTestExternal').addEventListener('click', testExternalSignals);

        view.addEventListener('viewshow', function () {
            showBanner('');
            switchTab('rules');
            loadAll();
        });
    };
});
