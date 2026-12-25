# The Container Apps environment moved to the app layer (ADR-0018): it is created and destroyed
# with the apps, so it costs nothing between test sessions. These blocks destroy the platform's
# copy once, on purpose. Before that apply, apps-destroy must have removed the apps running in it.
# After the move has been applied everywhere, this file can be deleted.
removed {
  from = azurerm_monitor_diagnostic_setting.environment

  lifecycle {
    destroy = true
  }
}

removed {
  from = azurerm_container_app_environment.main

  lifecycle {
    destroy = true
  }
}
