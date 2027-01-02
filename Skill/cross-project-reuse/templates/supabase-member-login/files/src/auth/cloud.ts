import { createClient } from "@supabase/supabase-js";
// Public browser configuration (publishable key only, never service role).
// RLS and the __PREFIX__* functions enforce all access.
export const cloud = createClient(
  import.meta.env.VITE_SUPABASE_URL,
  import.meta.env.VITE_SUPABASE_KEY,
  {
    auth: {
      persistSession: true,
      autoRefreshToken: true,
      detectSessionInUrl: true,
    },
  },
);
