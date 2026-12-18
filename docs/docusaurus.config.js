// @ts-check
/** @type {import('prism-react-renderer').PrismTheme} */
const dekafPrismTheme = {
  plain: {
    color: '#f0f8f3',
    backgroundColor: '#102824',
  },
  styles: [
    {types: ['comment', 'prolog', 'doctype', 'cdata'], style: {color: '#99afa8', fontStyle: 'italic'}},
    {types: ['keyword', 'builtin', 'constant', 'boolean'], style: {color: '#81e4bc'}},
    {types: ['function', 'class-name', 'attr-name'], style: {color: '#91cffa'}},
    {types: ['string', 'char', 'attr-value', 'number'], style: {color: '#ffd08d'}},
    {types: ['tag', 'selector', 'variable'], style: {color: '#e4c2ff'}},
    {types: ['inserted'], style: {color: '#a3c0aa'}},
    {types: ['deleted'], style: {color: '#e0a19b'}},
    {types: ['changed'], style: {color: '#ffd08d'}},
  ],
};

/**
 * Docusaurus renders a "Direct link to ..." anchor inside every heading. Converting the
 * built HTML back to Markdown would carry those into each emitted .md file and into
 * llms-full.txt, so drop them before the conversion runs.
 *
 * Hand-rolled rather than using unist-util-visit, which is only a transitive dependency.
 *
 * @returns {(tree: import('hast').Root) => void}
 */
function rehypeStripHeadingAnchors() {
  const isHashLink = (/** @type {any} */ node) =>
    node.type === 'element' &&
    node.tagName === 'a' &&
    []
      .concat(node.properties?.className ?? [])
      .includes('hash-link');

  return (tree) => {
    const walk = (/** @type {any} */ node) => {
      if (!Array.isArray(node.children)) {
        return;
      }
      node.children = node.children.filter((child) => !isHashLink(child));
      node.children.forEach(walk);
    };
    walk(tree);
  };
}

/** @type {import('@docusaurus/types').Config} */
const config = {
  title: 'Dekaf',
  tagline: 'Apache Kafka for .NET in pure C#',
  favicon: 'img/favicon.ico',

  url: 'https://dekaf.tomlonghurst.dev',
  baseUrl: '/',

  organizationName: 'thomhurst',
  projectName: 'Dekaf',

  headTags: [
    {
      tagName: 'link',
      attributes: {
        rel: 'icon',
        type: 'image/svg+xml',
        sizes: 'any',
        href: '/img/favicon.svg',
      },
    },
    {
      tagName: 'link',
      attributes: {
        rel: 'apple-touch-icon',
        sizes: '180x180',
        href: '/img/apple-touch-icon.png',
      },
    },
    {
      tagName: 'meta',
      attributes: {
        name: 'algolia-site-verification',
        content: '6EB30557717AAEE5',
      },
    },
    {
      tagName: 'script',
      attributes: {},
      innerHTML: `window.tlumaConfig = {
  source: 'thomhurst/dekaf',
  theme: 'auto',
  brandColor: 'slate',
  button: 'bottom-right',
  welcomePulse: true,
  edgePadding: '1rem',
  autoOpen: false,
  desktopFullscreenByDefault: false,
};`,
    },
  ],

  scripts: [
    {
      src: 'https://tluma.ai/widget.js',
      async: true,
    },
  ],

  onBrokenLinks: 'throw',

  plugins: [
    [
      '@signalwire/docusaurus-plugin-llms-txt',
      /** @type {import('@signalwire/docusaurus-plugin-llms-txt').PluginOptions} */
      ({
        siteTitle: 'Dekaf',
        siteDescription:
          'High-performance, pure C# Apache Kafka client library for .NET. Build producers and consumers with fluent builders and async streams.',
        // Categories come from URL path segments. Under /Dekaf/docs/, deeper values give
        // every root-level page its own single-entry section, so keep the index flat and
        // let each link's title and description carry the signal.
        depth: 1,
        enableDescriptions: true,
        content: {
          // Serve raw Markdown alongside each HTML page.
          enableMarkdownFiles: true,
          // Off by default; this is the single-file full corpus.
          enableLlmsFullTxt: true,
          // Emit absolute URLs. Relative links 404 once llms.txt is fetched away from the site.
          relativePaths: false,
          includeDocs: true,
          includeBlog: false,
          includePages: false,
          beforeDefaultRehypePlugins: [rehypeStripHeadingAnchors],
        },
      }),
    ],
  ],

  markdown: {
    hooks: {
      onBrokenMarkdownLinks: 'warn',
    },
  },

  i18n: {
    defaultLocale: 'en',
    locales: ['en'],
  },

  presets: [
    [
      'classic',
      /** @type {import('@docusaurus/preset-classic').Options} */
      ({
        docs: {
          sidebarPath: './sidebars.js',
          editUrl: 'https://github.com/thomhurst/Dekaf/tree/main/docs/',
        },
        blog: false,
        theme: {
          customCss: './src/css/custom.css',
        },
      }),
    ],
  ],

  themeConfig:
    /** @type {import('@docusaurus/preset-classic').ThemeConfig} */
    ({
      image: 'img/dekaf-social-card.png',
      navbar: {
        title: 'Dekaf',
        logo: {
          alt: 'Dekaf Logo',
          src: 'img/logo.svg',
          srcDark: 'img/logo-dark.svg',
        },
        items: [
          {
            type: 'docSidebar',
            sidebarId: 'tutorialSidebar',
            position: 'left',
            label: 'Documentation',
          },
          {
            to: '/docs/benchmarks',
            label: 'Benchmarks',
            position: 'left',
          },
          {
            href: 'https://www.nuget.org/packages/Dekaf',
            label: 'NuGet',
            position: 'right',
          },
          {
            href: 'https://github.com/thomhurst/Dekaf',
            label: 'GitHub',
            position: 'right',
          },
          {
            href: 'https://github.com/sponsors/thomhurst',
            label: 'Sponsor',
            position: 'right',
          },
        ],
      },
      footer: {
        style: 'dark',
        links: [
          {
            title: 'Docs',
            items: [
              {
                label: 'Getting Started',
                to: '/docs/getting-started',
              },
              {
                label: 'Producer Guide',
                to: '/docs/producer/basics',
              },
              {
                label: 'Consumer Guide',
                to: '/docs/consumer/basics',
              },
            ],
          },
          {
            title: 'More',
            items: [
              {
                label: 'GitHub',
                href: 'https://github.com/thomhurst/Dekaf',
              },
              {
                label: 'NuGet',
                href: 'https://www.nuget.org/packages/Dekaf',
              },
            ],
          },
          {
            title: 'More libraries',
            items: [
              {
                label: 'TUnit',
                href: 'https://tunit.dev/',
              },
              {
                label: 'ModularPipelines',
                href: 'https://modularpipelines.tomlonghurst.dev/',
              },
              {
                label: 'Respire',
                href: 'https://respire.tomlonghurst.dev/',
              },
              {
                label: 'Kevlar',
                href: 'https://kevlar.tomlonghurst.dev/',
              },
              {
                label: 'BDTest',
                href: 'https://bdtest.tomlonghurst.dev/',
              },
              {
                label: 'All projects',
                href: 'https://tomlonghurst.dev/',
              },
            ],
          },
        ],
        copyright: `Copyright © ${new Date().getFullYear()} Tom Longhurst. Built with Docusaurus.`,
      },
      prism: {
        theme: dekafPrismTheme,
        darkTheme: dekafPrismTheme,
        additionalLanguages: ['csharp', 'bash', 'json'],
      },
    }),
};

export default config;
