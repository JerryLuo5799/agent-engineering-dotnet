-- 样例工单库：所有期共用。改这里会影响全部期，改完要跑全部测试。
-- 日期基准：2026-11 第 4 周（周报覆盖 2026-11-23 ~ 2026-11-29）。

CREATE TABLE tickets (
    id          TEXT PRIMARY KEY,
    project     TEXT NOT NULL,
    title       TEXT NOT NULL,
    status      TEXT NOT NULL,   -- 待处理 / 进行中 / 阻塞 / 已解决（已修复，待验证后关闭）/ 已关闭
    priority    TEXT NOT NULL,   -- P1 / P2 / P3
    assignee    TEXT NOT NULL,
    due_date    TEXT NOT NULL,
    created_at  TEXT NOT NULL,   -- yyyy-MM-dd HH:mm（第 03 期起）
    updated_at  TEXT NOT NULL
);

-- 项目成员名单：工单负责人、待办负责人都必须在这里（第 02 期起用于业务校验）。
CREATE TABLE members (
    name        TEXT PRIMARY KEY,
    role        TEXT NOT NULL,
    email       TEXT NOT NULL
);

CREATE TABLE ticket_dependencies (
    ticket_id   TEXT NOT NULL REFERENCES tickets(id),
    depends_on  TEXT NOT NULL REFERENCES tickets(id),
    PRIMARY KEY (ticket_id, depends_on)
);

INSERT INTO tickets VALUES
 ('APP-38', 'APP', '升级报表服务的数据库驱动',       '进行中', 'P2', '李娜',   '2026-11-27', '2026-11-16 10:20', '2026-11-26 16:20'),
 ('APP-40', 'APP', '周报模板支持多项目汇总',         '待处理', 'P2', '王磊',   '2026-12-02', '2026-11-24 10:05', '2026-11-24 10:05'),
 ('APP-41', 'APP', '修复登录页在 Safari 上错位',     '已解决', 'P3', '赵敏',   '2026-11-25', '2026-11-20 15:10', '2026-11-25 18:40'),
 ('APP-42', 'APP', '导出周报时接口超时',             '阻塞',   'P1', '陈晨',   '2026-11-28', '2026-11-24 09:30', '2026-11-28 09:15'),
 ('APP-43', 'APP', '工单列表增加按负责人筛选',       '进行中', 'P3', '王磊',   '2026-12-05', '2026-11-25 11:00', '2026-11-27 14:30'),
 ('APP-44', 'APP', '审批通知邮件模板改版',           '待处理', 'P2', '赵敏',   '2026-12-08', '2026-11-23 11:00', '2026-11-23 11:00'),
 ('APP-45', 'APP', '报表导出偶发 500 错误',          '已解决', 'P1', '李娜',   '2026-11-28', '2026-11-25 10:30', '2026-11-27 16:00'),
 ('APP-46', 'APP', '移动端审批推送丢失',             '待处理', 'P1', '赵敏',   '2026-12-04', '2026-11-29 21:40', '2026-11-29 21:40'),
 ('OPS-7',  'OPS', '报表服务扩容到两个实例',         '进行中', 'P1', '周强',   '2026-11-30', '2026-11-26 14:00', '2026-11-28 17:50'),
 ('OPS-9',  'OPS', '整理上线检查清单',               '已关闭', 'P3', '周强',   '2026-11-20', '2026-11-13 09:00', '2026-11-20 09:30'),
 ('OPS-10', 'OPS', '数据库主从切换演练',             '已关闭', 'P1', '周强',   '2026-11-27', '2026-11-24 16:00', '2026-11-27 18:20');

INSERT INTO ticket_dependencies VALUES
 ('APP-42', 'APP-38'),
 ('APP-42', 'OPS-7'),
 ('APP-40', 'APP-42');

INSERT INTO members VALUES
 ('陈晨', '后端开发', 'chenchen@example.com'),
 ('李娜', '后端开发', 'lina@example.com'),
 ('王磊', '项目经理', 'wanglei@example.com'),
 ('赵敏', '前端开发', 'zhaomin@example.com'),
 ('周强', '运维',     'zhouqiang@example.com');
