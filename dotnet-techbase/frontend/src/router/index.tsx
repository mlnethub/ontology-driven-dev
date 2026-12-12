import { useEffect, useState, type ReactNode } from 'react'
import { Navigate, Route, Routes } from 'react-router-dom'
import { authApi } from '../api/auth'
import { useAuth } from '../stores/userStore'
import AdminLayout from '../layouts/AdminLayout'
import Login from '../pages/Login'
import AuthCallback from '../pages/AuthCallback'
import CustomerApply from '../pages/customer/CustomerApply'
import CustomerQuery from '../pages/customer/CustomerQuery'
import Todo from '../pages/workbench/Todo'
import Done from '../pages/workbench/Done'
import Requested from '../pages/workbench/Requested'
import FlowDefinitions from '../pages/flow/FlowDefinitions'
import FlowDesigner from '../pages/flow/FlowDesigner'
import FlowInstances from '../pages/flow/FlowInstances'
import FlowTasks from '../pages/flow/FlowTasks'
import UserManage from '../pages/system/UserManage'
import RoleManage from '../pages/system/RoleManage'
import PermissionManage from '../pages/system/PermissionManage'
import ResourceManage from '../pages/system/ResourceManage'

function Loading() {
  return <div style={{ padding: 40, color: '#5b6e8c' }}>加载中…</div>
}

function RequireAuth({ children }: { children: ReactNode }) {
  const { token, user, ready, setInfo } = useAuth()
  const [loading, setLoading] = useState(false)
  const [failed, setFailed] = useState(false)

  useEffect(() => {
    if (!ready || !token || user) return
    setLoading(true)
    setFailed(false)
    authApi
      .info()
      .then((p) => setInfo(p))
      .catch(() => setFailed(true))
      .finally(() => setLoading(false))
  }, [ready, token, user, setInfo])

  // OIDC 会话尚未恢复完成
  if (!ready) return <Loading />
  if (!token) return <Navigate to="/login" replace />
  if (loading || (!user && !failed)) return <Loading />
  if (failed) return <Navigate to="/login" replace />
  return <>{children}</>
}

export default function AppRoutes() {
  return (
    <Routes>
      <Route path="/login" element={<Login />} />
      <Route path="/auth/callback" element={<AuthCallback />} />
      <Route
        path="/"
        element={
          <RequireAuth>
            <AdminLayout />
          </RequireAuth>
        }
      >
        <Route index element={<Navigate to="/customer/apply" replace />} />
        <Route path="customer/apply" element={<CustomerApply />} />
        <Route path="customer/query" element={<CustomerQuery />} />
        <Route path="workbench/todo" element={<Todo />} />
        <Route path="workbench/done" element={<Done />} />
        <Route path="workbench/requested" element={<Requested />} />
        <Route path="flow/definitions" element={<FlowDefinitions />} />
        <Route path="flow/designer/:id" element={<FlowDesigner />} />
        <Route path="flow/instances" element={<FlowInstances />} />
        <Route path="flow/tasks" element={<FlowTasks />} />
        <Route path="system/users" element={<UserManage />} />
        <Route path="system/roles" element={<RoleManage />} />
        <Route path="system/permissions" element={<PermissionManage />} />
        <Route path="system/resources" element={<ResourceManage />} />
      </Route>
      <Route path="*" element={<Navigate to="/" replace />} />
    </Routes>
  )
}
