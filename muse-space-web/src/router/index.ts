import { createRouter, createWebHistory } from 'vue-router'
import type { RouteRecordRaw } from 'vue-router'
import projectRoutes from './modules/projects'
import { useAuthStore } from '@/store/modules/auth'

const routes: RouteRecordRaw[] = [
  {
    path: '/',
    redirect: '/projects',
  },
  {
    path: '/login',
    name: 'Login',
    component: () => import('@/views/LoginView.vue'),
    meta: { public: true },
  },
  {
    path: '/collaboration-review/:projectId/:chapterId',
    name: 'ProtectedAuthorIndependentReview',
    component: () => import('@/views/projects/chapters/detail/ProtectedAuthorIndependentReview.vue'),
    props: true,
  },
  ...projectRoutes,
  {
    path: '/about',
    name: 'About',
    component: () => import('@/views/AboutView.vue'),
    meta: { public: true },
  },
  {
    path: '/character-pool',
    name: 'CharacterPool',
    component: () => import('@/views/character-pool/index.vue'),
  },
  {
    path: '/admin/users',
    name: 'AdminUsers',
    component: () => import('@/views/admin/UsersView.vue'),
    meta: { requiresAdmin: true },
  },
  {
    path: '/admin/projects',
    name: 'AdminProjects',
    component: () => import('@/views/admin/ProjectsView.vue'),
    meta: { requiresAdmin: true },
  },
  {
    path: '/admin/agent-runs',
    name: 'AdminAgentRuns',
    component: () => import('@/views/admin/AgentRunsView.vue'),
    meta: { requiresAdmin: true },
  },
  {
    path: '/admin/feature-flags',
    name: 'AdminFeatureFlags',
    component: () => import('@/views/admin/FeatureFlagsView.vue'),
    meta: { requiresAdmin: true },
  },
  {
    path: '/:pathMatch(.*)*',
    name: 'NotFound',
    component: () => import('@/views/NotFound.vue'),
  },
]

const router = createRouter({
  history: createWebHistory(import.meta.env.BASE_URL),
  routes,
})

// 全局路由守卫：管理员专属路由需要 Admin JWT
router.beforeEach((to) => {
  if (to.meta.requiresAdmin) {
    const authStore = useAuthStore()
    if (!authStore.isTokenValid() || !authStore.isAdmin) {
      return { path: '/login' }
    }
  }
})

export default router
