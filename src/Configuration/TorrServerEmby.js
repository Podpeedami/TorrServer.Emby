define([], function () {
    return function (page) {
        const pluginId = "9a14c2f8-6c31-4f4e-9d2a-81e6a7c50b43";

        page.addEventListener("viewshow", function () {
            Dashboard.showLoadingMsg();

            ApiClient.getPluginConfiguration(pluginId).then(function (config) {
                page.querySelector("#Enabled").checked = !!config.Enabled;
                page.querySelector("#TorrServerUrl").value = config.TorrServerUrl || "";
                page.querySelector("#FilmsPath").value = config.FilmsPath || "";
                page.querySelector("#SeriesPath").value = config.SeriesPath || "";
                page.querySelector("#SyncIntervalMinutes").value =
                    config.SyncIntervalMinutes || 1;

                Dashboard.hideLoadingMsg();
            }).catch(function (error) {
                console.error("TorrServer: ошибка загрузки настроек", error);
                Dashboard.hideLoadingMsg();
            });
        });

        page.querySelector("#TorrServerForm").addEventListener("submit", function (event) {
            event.preventDefault();
            Dashboard.showLoadingMsg();

            ApiClient.getPluginConfiguration(pluginId).then(function (config) {
                config.Enabled = page.querySelector("#Enabled").checked;
                config.TorrServerUrl = page.querySelector("#TorrServerUrl").value.trim();
                config.FilmsPath = page.querySelector("#FilmsPath").value.trim();
                config.SeriesPath = page.querySelector("#SeriesPath").value.trim();
                config.SyncIntervalMinutes = Number(
                    page.querySelector("#SyncIntervalMinutes").value
                );

                return ApiClient.updatePluginConfiguration(pluginId, config);
            }).then(function (result) {
                Dashboard.processPluginConfigurationUpdateResult(result);
            }).catch(function (error) {
                console.error("TorrServer: ошибка сохранения настроек", error);
                Dashboard.hideLoadingMsg();
            });
        });

        page.querySelector("#SyncNow").addEventListener("click", function () {
            const button = page.querySelector("#SyncNow");
            const status = page.querySelector("#SyncNowStatus");

            button.disabled = true;
            status.textContent = "Отправка запроса...";

            ApiClient.ajax({
                type: "POST",
                url: ApiClient.getUrl("TorrServer/Sync")
            }).then(function (response) {
                status.textContent = response.Message || "Запрос обработан.";
            }).catch(function (error) {
                console.error("TorrServer: ошибка ручной синхронизации", error);
                status.textContent = "Не удалось отправить запрос на синхронизацию.";
            }).finally(function () {
                button.disabled = false;
            });
        });
    };
});
