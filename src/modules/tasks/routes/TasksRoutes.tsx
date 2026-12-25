import { Routes, Route, Navigate } from "react-router-dom";
import { PluginGate } from "@/modules/shared/plugins";
import { PermissionRoute } from "@/components/permissions/PermissionRoute";
import TasksHomePage from "../pages/TasksHomePage";
import ProjectTasksPage from "../pages/ProjectTasksPage";
import DailyTasksPage from "../pages/DailyTasksPage";

export function TasksRoutes() {
  return (
    <Routes>
      {/* Default route redirects to projects */}
      <Route index element={<Navigate to="projects" replace />} />

      {/* Daily tasks route (kept for backward compatibility) — needs projects:read */}
      <Route path="daily" element={<PermissionRoute module="projects" action="read"><DailyTasksPage /></PermissionRoute>} />

      {/* Projects routes — plugin-gated (PL0004PROJECTS) AND permission-gated (projects:read),
          matching backend RBAC enforcement so a role without access can't open the pages. */}
      <Route path="projects" element={<PermissionRoute module="projects" action="read"><PluginGate code="PL0004PROJECTS"><TasksHomePage /></PluginGate></PermissionRoute>} />
      <Route path="projects/:projectId" element={<PermissionRoute module="projects" action="read"><PluginGate code="PL0004PROJECTS"><ProjectTasksPage /></PluginGate></PermissionRoute>} />

      {/* Catch all for tasks - redirect to projects */}
      <Route path="*" element={<Navigate to="projects" replace />} />
    </Routes>
  );
}