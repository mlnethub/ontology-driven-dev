/**
 * 工具名 → 中文状态短句。
 * 后端 tool_call / tool_result 的 name 为工具标识，这里翻译成面向用户的进度提示。
 */

const CALL_LABELS: Record<string, string> = {
  query_customer: '正在查询客户数据…',
  query_customer_list: '正在查询客户列表…',
  query_customer_detail: '正在查询客户详情…',
  query_flow: '正在查询流程定义…',
  query_flow_instance: '正在查询流程实例…',
  query_flow_task: '正在查询待办任务…',
  query_workbench: '正在查询工作台数据…',
  query_todo: '正在查询待办事项…',
  query_permission: '正在查询权限信息…',
  query_user: '正在查询用户信息…',
  query_role: '正在查询角色信息…',
  query_statistics: '正在统计业务数据…',
  query_report: '正在生成统计报表…',
  query_dictionary: '正在查询字典数据…',
  query_menu: '正在查询菜单配置…',
  search: '正在检索知识库…',
  navigate: '正在定位功能页面…',
}

const RESULT_LABELS: Record<string, string> = {
  query_customer: '已获取客户数据',
  query_customer_list: '已获取客户列表',
  query_customer_detail: '已获取客户详情',
  query_flow: '已获取流程定义',
  query_flow_instance: '已获取流程实例',
  query_flow_task: '已获取待办任务',
  query_workbench: '已获取工作台数据',
  query_todo: '已获取待办事项',
  query_permission: '已获取权限信息',
  query_user: '已获取用户信息',
  query_role: '已获取角色信息',
  query_statistics: '已完成数据统计',
  query_report: '已生成统计报表',
  query_dictionary: '已获取字典数据',
  query_menu: '已获取菜单配置',
  search: '已完成检索',
  navigate: '已定位功能页面',
}

/** 工具调用中的中文状态。 */
export function toolCallText(name: string): string {
  return CALL_LABELS[name] || `正在执行 ${name}…`
}

/** 工具执行结果的中文状态。 */
export function toolResultText(name: string, ok: boolean): string {
  const label = RESULT_LABELS[name] || `${name} 执行完成`
  return ok ? label : `${name} 执行失败`
}
