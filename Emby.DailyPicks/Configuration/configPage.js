define(['loading', 'toast', 'emby-input', 'emby-button', 'emby-select', 'emby-checkbox'], function (loading, toast) {
    'use strict';

    var PLUGIN_ID = '8b4d7e2a-3f1c-4a9e-b62d-9c5f0e81a4b2';

    function genId() {
        return Math.random().toString(16).slice(2, 10);
    }

    function escapeHtml(s) {
        return String(s || '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;');
    }

    function parseCsv(s) {
        return String(s || '')
            .split(/[,，;；\n\r]+/)
            .map(function (x) { return x.trim(); })
            .filter(Boolean);
    }

    return function (view) {
        var currentConfig = { Llm: {}, External: {}, Rules: [] };
        var serverStatus = { Libraries: [], Users: [], RuleStatuses: [] };
        var editingIndex = -1;

        function ensureLlmDefaults(cfg) {
            if (!cfg.Llm || typeof cfg.Llm !== 'object') {
                cfg.Llm = {};
            }
            if (cfg.Llm.Enabled == null) cfg.Llm.Enabled = false;
            if (!cfg.Llm.ApiBaseUrl) cfg.Llm.ApiBaseUrl = '';
            if (!cfg.Llm.ApiKey) cfg.Llm.ApiKey = '';
            if (!cfg.Llm.Model) cfg.Llm.Model = 'gpt-4o-mini';
            if (!cfg.Llm.ApiStyle) cfg.Llm.ApiStyle = 'auto';
            if (!cfg.Llm.TimeoutSeconds) cfg.Llm.TimeoutSeconds = 90;
            if (!cfg.Llm.RecallMultiplier) cfg.Llm.RecallMultiplier = 3;

            if (!cfg.External || typeof cfg.External !== 'object') {
                cfg.External = {};
            }
            if (cfg.External.WeatherEnabled == null) cfg.External.WeatherEnabled = false;
            if (!cfg.External.WeatherLocationName) cfg.External.WeatherLocationName = '';
            if (!cfg.External.WeatherLatitude) cfg.External.WeatherLatitude = '';
            if (!cfg.External.WeatherLongitude) cfg.External.WeatherLongitude = '';
            if (!cfg.External.TmdbApiKey) cfg.External.TmdbApiKey = '';
        }

        function renderLlmSettings() {
            ensureLlmDefaults(currentConfig);
            var llm = currentConfig.Llm;
            view.querySelector('#llmEnabled').checked = !!llm.Enabled;
            view.querySelector('#llmBaseUrl').value = llm.ApiBaseUrl || '';
            view.querySelector('#llmApiKey').value = llm.ApiKey || '';
            view.querySelector('#llmModel').value = llm.Model || 'gpt-4o-mini';
            view.querySelector('#llmApiStyle').value = llm.ApiStyle || 'auto';
            view.querySelector('#llmTimeout').value = llm.TimeoutSeconds || 90;
            view.querySelector('#llmRecallMult').value = llm.RecallMultiplier || 3;
            toggleLlmBox();

            var ext = currentConfig.External;
            view.querySelector('#extWeatherEnabled').checked = !!ext.WeatherEnabled;
            view.querySelector('#extWeatherLoc').value = ext.WeatherLocationName || '';
            view.querySelector('#extWeatherLat').value = ext.WeatherLatitude || '';
            view.querySelector('#extWeatherLon').value = ext.WeatherLongitude || '';
            view.querySelector('#extTmdbKey').value = ext.TmdbApiKey || '';
        }

        function readExternalSettingsFromDom() {
            return {
                WeatherEnabled: !!view.querySelector('#extWeatherEnabled').checked,
                WeatherLocationName: (view.querySelector('#extWeatherLoc').value || '').trim(),
                WeatherLatitude: (view.querySelector('#extWeatherLat').value || '').trim(),
                WeatherLongitude: (view.querySelector('#extWeatherLon').value || '').trim(),
                TmdbApiKey: (view.querySelector('#extTmdbKey').value || '').trim()
            };
        }

        function readLlmSettingsFromDom() {
            return {
                Enabled: !!view.querySelector('#llmEnabled').checked,
                ApiBaseUrl: (view.querySelector('#llmBaseUrl').value || '').trim(),
                ApiKey: (view.querySelector('#llmApiKey').value || '').trim(),
                Model: (view.querySelector('#llmModel').value || 'gpt-4o-mini').trim(),
                ApiStyle: view.querySelector('#llmApiStyle').value || 'auto',
                TimeoutSeconds: Math.max(15, Math.min(180, parseInt(view.querySelector('#llmTimeout').value, 10) || 90)),
                RecallMultiplier: Math.max(2, Math.min(4, parseInt(view.querySelector('#llmRecallMult').value, 10) || 3))
            };
        }

        function toggleLlmBox() {
            var enabled = !!view.querySelector('#llmEnabled').checked;
            view.querySelector('#llmFieldsBox').style.opacity = enabled ? '1' : '0.55';
        }

        function statusByRuleId(id) {
            var list = serverStatus.RuleStatuses || [];
            for (var i = 0; i < list.length; i++) {
                if (list[i].RuleId === id) {
                    return list[i];
                }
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

        function showBanner(msg) {
            var el = view.querySelector('#dpResultBanner');
            if (!msg) {
                el.style.display = 'none';
                el.textContent = '';
                return;
            }
            el.textContent = msg;
            el.style.display = 'block';
        }

        function populateUserSelects() {
            var users = serverStatus.Users || [];
            var exclSel = view.querySelector('#fExcludePlayedUser');
            var plSel = view.querySelector('#fPlaylistUser');
            var profSel = view.querySelector('#fProfileUser');

            exclSel.innerHTML = '<option value="">不按观看状态过滤（多用户共享推荐）</option>';
            plSel.innerHTML = '<option value="">自动使用默认管理员</option>';
            profSel.innerHTML = '<option value="">全站多用户聚合画像 + 协同过滤（推荐）</option>';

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
                o3.textContent = '仅学习用户「' + u.Name + '」的个人口味';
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

            listEl.innerHTML = rules.map(function (r, idx) {
                var st = statusByRuleId(r.Id);
                var libIds = parseCsv(r.LibraryIds);
                var libNames = libIds.length
                    ? libIds.map(function (id) { return libMap[id] || ('#' + id); }).join(', ')
                    : '全部媒体库';
                var mediaLabel = r.MediaTypes === 'Series' ? '剧集' : (r.MediaTypes === 'Both' ? '电影+剧集' : '电影');
                var outLabel = r.OutputType === 'Playlist' ? '播放列表' : (r.OutputType === 'VirtualOnly' ? '千人千面接口' : '合集');
                var targetInfo = st && st.LastTargetId ? (' ID:' + st.LastTargetId) : (' Rule:' + r.Id);
                var perUserBadge = (st && st.PerUserCount > 0)
                    ? ('<span class="dp-badge">千人千面 ' + st.PerUserCount + '人</span>')
                    : '';
                var lastInfo = st && st.LastDate
                    ? ('上次刷新: ' + st.LastDate + '（当前 ' + st.CurrentCount + ' 项 / 冷却记录 ' + st.CooldownTrackedCount + ' 项）')
                    : '尚未执行过刷新';
                var filters = [];
                filters.push('算法:' + (r.SelectionMode || 'SmartTaste') + (r.UseLlm ? '+LLM' : ''));
                if (Number(r.MinRating) > 0) filters.push('评分≥' + r.MinRating);
                if (r.MediaTypes === 'Both' && Number(r.MovieRatioPercent) > 0) filters.push('电影' + r.MovieRatioPercent + '%');
                if (Number(r.MinYear) > 0 || Number(r.MaxYear) > 0) filters.push('年份 ' + (r.MinYear || '') + '~' + (r.MaxYear || ''));
                if (r.BoostTags) filters.push('加权: ' + r.BoostTags);
                var themeLine = (st && st.LastTheme)
                    ? ('<br/><span style="color:#67d65e;">今日主题「' + escapeHtml(st.LastTheme) + '」</span>' + (st.LastEditorial ? (' — ' + escapeHtml(st.LastEditorial.slice(0, 90)) + (st.LastEditorial.length > 90 ? '…' : '')) : ''))
                    : '';

                return '<div class="dp-rule-row' + (r.Enabled ? '' : ' dp-disabled') + '" data-idx="' + idx + '">' +
                    '<div>' +
                        '<div class="dp-rule-title">' +
                            '<span>' + escapeHtml(r.Name) + '</span>' +
                            '<span class="dp-badge ' + (r.Enabled ? '' : 'dp-badge-muted') + '">' + (r.Enabled ? '已启用' : '已停用') + '</span>' +
                            '<span class="dp-badge dp-badge-blue">' + escapeHtml(outLabel + targetInfo) + '</span>' +
                            perUserBadge +
                            '<span class="dp-badge dp-badge-muted">' + escapeHtml(mediaLabel + ' · ' + r.Count + '项 · 冷却' + r.CooldownDays + '天') + '</span>' +
                        '</div>' +
                        '<div class="dp-rule-meta">' +
                            '来源: ' + escapeHtml(libNames) + (filters.length ? ' ｜ ' + escapeHtml(filters.join(' · ')) : '') +
                            '<br/>' + escapeHtml(lastInfo) + themeLine +
                        '</div>' +
                    '</div>' +
                    '<div class="dp-actions">' +
                        '<button is="emby-button" type="button" class="raised dp-btn-edit" data-idx="' + idx + '">编辑</button>' +
                        '<button is="emby-button" type="button" class="raised dp-btn-rotate" data-idx="' + idx + '">换一批</button>' +
                        '<button is="emby-button" type="button" class="raised dp-btn-del" data-idx="' + idx + '">删除</button>' +
                    '</div>' +
                '</div>';
            }).join('');

            listEl.querySelectorAll('.dp-btn-edit').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    openEditor(parseInt(btn.getAttribute('data-idx'), 10));
                });
            });
            listEl.querySelectorAll('.dp-btn-rotate').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    var idx = parseInt(btn.getAttribute('data-idx'), 10);
                    var rule = (currentConfig.Rules || [])[idx];
                    if (rule) {
                        saveConfig().then(function () {
                            return triggerRun(rule.Id, true);
                        });
                    }
                });
            });
            listEl.querySelectorAll('.dp-btn-del').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    var idx = parseInt(btn.getAttribute('data-idx'), 10);
                    if (idx >= 0 && idx < currentConfig.Rules.length) {
                        currentConfig.Rules.splice(idx, 1);
                        if (editingIndex === idx) {
                            closeEditor();
                        }
                        renderRulesList();
                        toast('已从列表移除，点击「保存配置」生效');
                    }
                });
            });
        }

        function togglePlaylistUserVisibility() {
            var wrap = view.querySelector('#fPlaylistUserWrap');
            var outType = view.querySelector('#fOutputType').value;
            wrap.style.display = outType === 'Playlist' ? '' : 'none';
        }

        function toggleSmartOptionsVisibility() {
            var box = view.querySelector('#fSmartOptionsBox');
            var mode = view.querySelector('#fSelectionMode').value;
            box.style.display = mode === 'SmartTaste' ? '' : 'none';
        }

        function openEditor(index, presetRule) {
            editingIndex = index;
            var r = presetRule || (index >= 0 ? currentConfig.Rules[index] : {
                Id: genId(),
                Enabled: true,
                Name: '今日推荐',
                OutputType: 'BoxSet',
                PlaylistUserId: '',
                MediaTypes: 'Both',
                LibraryIds: '',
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
                MovieRatioPercent: 50,
                DiversityStrength: 0.35,
                ExplorationPercent: 25,
                DedupByWork: true
            });

            view.querySelector('#dpEditorTitle').textContent = index >= 0 ? ('编辑规则：' + r.Name) : '新建精选规则';
            view.querySelector('#fName').value = r.Name || '';
            view.querySelector('#fOutputType').value = r.OutputType || 'BoxSet';
            view.querySelector('#fMediaTypes').value = r.MediaTypes || 'Movie';
            view.querySelector('#fSelectionMode').value = r.SelectionMode || 'SmartTaste';
            view.querySelector('#fCount').value = r.Count != null ? r.Count : 30;
            view.querySelector('#fCooldownDays').value = r.CooldownDays != null ? r.CooldownDays : 30;
            view.querySelector('#fMinRating').value = r.MinRating != null ? r.MinRating : 0;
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

            renderLibraryCheckboxes(r.LibraryIds || '');
            togglePlaylistUserVisibility();
            toggleSmartOptionsVisibility();

            var card = view.querySelector('#dpEditorCard');
            card.style.display = 'block';
            card.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
        }

        function closeEditor() {
            editingIndex = -1;
            view.querySelector('#dpEditorCard').style.display = 'none';
        }

        function readRuleFromEditor() {
            var name = (view.querySelector('#fName').value || '').trim();
            if (!name) {
                toast('请填写规则 / 目标合集名称');
                return null;
            }
            var selectedLibs = [];
            view.querySelectorAll('.dp-lib-cb').forEach(function (cb) {
                if (cb.checked) {
                    selectedLibs.push(cb.value);
                }
            });
            var existingId = (editingIndex >= 0 && currentConfig.Rules[editingIndex])
                ? currentConfig.Rules[editingIndex].Id
                : genId();

            return {
                Id: existingId || genId(),
                Enabled: !!view.querySelector('#fEnabled').checked,
                Name: name,
                OutputType: view.querySelector('#fOutputType').value || 'BoxSet',
                PlaylistUserId: view.querySelector('#fPlaylistUser').value || '',
                MediaTypes: view.querySelector('#fMediaTypes').value || 'Movie',
                LibraryIds: selectedLibs.join(','),
                MinRating: parseFloat(view.querySelector('#fMinRating').value) || 0,
                MinYear: parseInt(view.querySelector('#fMinYear').value, 10) || 0,
                MaxYear: parseInt(view.querySelector('#fMaxYear').value, 10) || 0,
                IncludeGenres: (view.querySelector('#fIncludeGenres').value || '').trim(),
                ExcludeGenres: (view.querySelector('#fExcludeGenres').value || '').trim(),
                IncludeTags: (view.querySelector('#fIncludeTags').value || '').trim(),
                ExcludeTags: (view.querySelector('#fExcludeTags').value || '').trim(),
                BoostTags: (view.querySelector('#fBoostTags').value || '').trim(),
                ExcludePlayedForUserId: view.querySelector('#fExcludePlayedUser').value || '',
                Count: Math.max(1, parseInt(view.querySelector('#fCount').value, 10) || 30),
                CooldownDays: Math.max(0, parseInt(view.querySelector('#fCooldownDays').value, 10) || 0),
                MaxPerLeadPerson: Math.max(0, parseInt(view.querySelector('#fMaxPerLead').value, 10) || 0),
                SelectionMode: view.querySelector('#fSelectionMode').value || 'SmartTaste',
                ProfileUserId: view.querySelector('#fProfileUser').value || '',
                MovieRatioPercent: Math.max(0, Math.min(100, parseInt(view.querySelector('#fMovieRatio').value, 10) || 0)),
                DiversityStrength: Math.max(0, Math.min(0.8, parseFloat(view.querySelector('#fDiversity').value) || 0)),
                ExplorationPercent: Math.max(0, Math.min(60, parseInt(view.querySelector('#fExplorePct').value, 10) || 0)),
                UseLlm: !!view.querySelector('#fUseLlm').checked,
                WriteBoxSetOverview: !!view.querySelector('#fWriteOverview').checked,
                CuratorPrompt: (view.querySelector('#fCuratorPrompt').value || '').trim(),
                EnablePerUserPicks: !!view.querySelector('#fEnablePerUser').checked,
                EnablePerUserLlm: !!view.querySelector('#fEnablePerUserLlm').checked,
                EnableRichDimensions: !!view.querySelector('#fEnableRichDims').checked,
                AllowNostalgiaRewatch: !!view.querySelector('#fAllowRewatch').checked,
                DedupByWork: !!view.querySelector('#fDedupByWork').checked
            };
        }

        function loadAll() {
            loading.show();
            return Promise.all([
                ApiClient.getPluginConfiguration(PLUGIN_ID),
                ApiClient.getJSON(ApiClient.getUrl('DailyPicks/Status')).catch(function () {
                    return { Libraries: [], Users: [], RuleStatuses: [] };
                })
            ]).then(function (arr) {
                currentConfig = arr[0] || { Llm: {}, Rules: [] };
                if (!Array.isArray(currentConfig.Rules)) {
                    currentConfig.Rules = [];
                }
                ensureLlmDefaults(currentConfig);
                serverStatus = arr[1] || { Libraries: [], Users: [], RuleStatuses: [] };
                populateUserSelects();
                renderLlmSettings();
                renderRulesList();
                loading.hide();
            }).catch(function (err) {
                loading.hide();
                toast('加载配置失败: ' + (err && err.message ? err.message : err));
            });
        }

        function saveConfig() {
            currentConfig.Llm = readLlmSettingsFromDom();
            currentConfig.External = readExternalSettingsFromDom();
            loading.show();
            return ApiClient.updatePluginConfiguration(PLUGIN_ID, currentConfig).then(function (res) {
                loading.hide();
                Dashboard.processPluginConfigurationUpdateResult(res);
                return res;
            }).catch(function (err) {
                loading.hide();
                toast('保存失败: ' + (err && err.message ? err.message : err));
                throw err;
            });
        }

        function testExternalSignals() {
            var ext = readExternalSettingsFromDom();
            loading.show();
            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('DailyPicks/TestExternal'),
                data: JSON.stringify(ext),
                contentType: 'application/json',
                dataType: 'json'
            }).then(function (resp) {
                loading.hide();
                var lines = [];
                if (resp && resp.WeatherConfigured) {
                    lines.push(resp.WeatherSuccess
                        ? ('天气信号正常：' + resp.WeatherSummary)
                        : ('天气信号失败：' + (resp.WeatherError || '未知错误')));
                } else {
                    lines.push('天气信号：未填写经纬度（已关闭）');
                }
                if (resp && resp.TmdbConfigured) {
                    lines.push(resp.TmdbSuccess
                        ? ('TMDB 热播正常：获取到 ' + resp.TmdbTrendingCount + ' 部本周热播影视')
                        : ('TMDB 热播失败：' + (resp.TmdbError || '未知错误')));
                } else {
                    lines.push('TMDB 热播：未填写 API Key（已关闭）');
                }
                showBanner(lines.join('\n'));
                toast('环境信号检测完成');
            }).catch(function (err) {
                loading.hide();
                toast('检测请求失败: ' + (err && err.message ? err.message : err));
            });
        }

        function testLlmConnection() {
            var llm = readLlmSettingsFromDom();
            if (!llm.ApiBaseUrl || !llm.ApiKey) {
                toast('请先填写 API Base URL 和 API Key');
                return;
            }
            loading.show();
            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('DailyPicks/TestLlm'),
                data: JSON.stringify({
                    ApiBaseUrl: llm.ApiBaseUrl,
                    ApiKey: llm.ApiKey,
                    Model: llm.Model,
                    ApiStyle: llm.ApiStyle,
                    TimeoutSeconds: Math.min(llm.TimeoutSeconds || 30, 30)
                }),
                contentType: 'application/json',
                dataType: 'json'
            }).then(function (resp) {
                loading.hide();
                if (resp && resp.Success) {
                    showBanner('LLM 连通性测试成功！\n接口: ' + resp.EndpointUsed + '\n回复: ' + resp.Reply);
                    toast('LLM 连接成功');
                } else {
                    showBanner('LLM 连接失败：' + (resp && resp.Error ? resp.Error : '未知错误'));
                    toast('LLM 连接失败');
                }
            }).catch(function (err) {
                loading.hide();
                toast('测试请求失败: ' + (err && err.message ? err.message : err));
            });
        }

        function triggerRun(ruleId, forceRotate) {
            loading.show();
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
                loading.hide();
                var results = (resp && resp.Results) || [];
                if (!results.length) {
                    showBanner('没有可执行的已启用规则。');
                } else {
                    var lines = results.map(function (r) {
                        var idPart = r.TargetId ? (' [' + r.OutputType + ' ID=' + r.TargetId + ']') : '';
                        return '• ' + r.RuleName + idPart + '：' + r.Message;
                    });
                    showBanner(lines.join('\n'));
                }
                toast('每日精选同步完成');
                return loadAll();
            }).catch(function (err) {
                loading.hide();
                toast('执行失败: ' + (err && err.message ? err.message : err));
            });
        }

        view.querySelector('#fOutputType').addEventListener('change', togglePlaylistUserVisibility);
        view.querySelector('#fSelectionMode').addEventListener('change', toggleSmartOptionsVisibility);
        view.querySelector('#llmEnabled').addEventListener('change', toggleLlmBox);
        view.querySelector('#btnTestLlm').addEventListener('click', testLlmConnection);
        view.querySelector('#btnTestExternal').addEventListener('click', testExternalSignals);

        view.querySelector('#btnAddMixedPreset').addEventListener('click', function () {
            openEditor(-1, {
                Id: genId(),
                Enabled: true,
                Name: '今日推荐',
                OutputType: 'BoxSet',
                PlaylistUserId: '',
                MediaTypes: 'Both',
                LibraryIds: '',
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
                MovieRatioPercent: 50,
                DiversityStrength: 0.35,
                ExplorationPercent: 25,
                DedupByWork: true
            });
        });

        view.querySelector('#btnAddMoviePreset').addEventListener('click', function () {
            openEditor(-1, {
                Id: genId(),
                Enabled: true,
                Name: '每日电影精选',
                OutputType: 'BoxSet',
                PlaylistUserId: '',
                MediaTypes: 'Movie',
                LibraryIds: '',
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
                CooldownDays: 30,
                MaxPerLeadPerson: 1,
                SelectionMode: 'SmartTaste',
                ProfileUserId: '',
                MovieRatioPercent: 50,
                DiversityStrength: 0.35,
                ExplorationPercent: 25,
                DedupByWork: true
            });
        });

        view.querySelector('#btnAddSeriesPreset').addEventListener('click', function () {
            openEditor(-1, {
                Id: genId(),
                Enabled: true,
                Name: '每日剧集精选',
                OutputType: 'BoxSet',
                PlaylistUserId: '',
                MediaTypes: 'Series',
                LibraryIds: '',
                MinRating: 7.5,
                MinYear: 0,
                MaxYear: 0,
                IncludeGenres: '',
                ExcludeGenres: '',
                IncludeTags: '',
                ExcludeTags: '',
                BoostTags: '',
                ExcludePlayedForUserId: '',
                Count: 20,
                CooldownDays: 30,
                MaxPerLeadPerson: 2,
                SelectionMode: 'SmartTaste',
                ProfileUserId: '',
                MovieRatioPercent: 50,
                DiversityStrength: 0.35,
                ExplorationPercent: 25,
                DedupByWork: true
            });
        });

        view.querySelector('#btnAddCustomRule').addEventListener('click', function () {
            openEditor(-1);
        });

        view.querySelector('#btnApplyRule').addEventListener('click', function () {
            var rule = readRuleFromEditor();
            if (!rule) return;
            if (editingIndex >= 0) {
                currentConfig.Rules[editingIndex] = rule;
            } else {
                currentConfig.Rules.push(rule);
            }
            closeEditor();
            renderRulesList();
            saveConfig();
        });

        view.querySelector('#btnCancelEdit').addEventListener('click', closeEditor);

        view.querySelector('#btnSaveAll').addEventListener('click', function () {
            saveConfig();
        });

        view.querySelector('#btnRunAll').addEventListener('click', function () {
            saveConfig().then(function () { return triggerRun('', false); });
        });

        view.querySelector('#btnForceAll').addEventListener('click', function () {
            saveConfig().then(function () { return triggerRun('', true); });
        });

        view.addEventListener('viewshow', function () {
            showBanner('');
            loadAll();
        });
    };
});
