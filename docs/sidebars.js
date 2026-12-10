/** @type {import('@docusaurus/plugin-content-docs').SidebarsConfig} */
const sidebars = {
  tutorialSidebar: [
    {
      type: 'category',
      label: 'Start Here',
      items: [
        'intro',
        'getting-started',
        'compatibility',
        'kafka-feature-support',
        'migrating-from-confluent-kafka',
        'configuration/confluent-migration',
      ],
    },
    {
      type: 'category',
      label: 'Producer',
      items: [
        'producer/basics',
        'producer/topic-producer',
        'producer/batch-production',
        'producer/fire-and-forget',
        'producer/headers',
        'producer/partitioning',
        'producer/transactions',
        {
          type: 'category',
          label: 'Transactional Outbox',
          link: { type: 'doc', id: 'producer/outbox/index' },
          items: [
            'producer/outbox/entity-framework-core',
            'producer/outbox/dynamodb',
            'producer/outbox/custom-stores',
          ],
        },
      ],
    },
    {
      type: 'category',
      label: 'Consumer',
      items: [
        'consumer/basics',
        'consumer/delivery-semantics',
        'consumer/filtering-and-routing',
        'consumer/offset-management',
        'consumer/consumer-groups',
        'consumer/share-consumers',
        'consumer/partitioned-processing-api',
        'consumer/linq-extensions',
        'consumer/dead-letter-queues',
        'consumer/manual-assignment',
        'consumer/mirrormaker-offset-translation',
      ],
    },
    {
      type: 'category',
      label: 'Configuration & Hosting',
      items: [
        'configuration/presets',
        'configuration/producer-options',
        'configuration/consumer-options',
        'configuration/memory-budget',
        'configuration/client-dns-lookup',
        'configuration/proxy',
        'dependency-injection',
        'hosted-services',
        'aspire',
      ],
    },
    {
      type: 'category',
      label: 'Serialization & Compression',
      items: [
        'serialization/built-in',
        'serialization/json',
        'serialization/schema-registry',
        'serialization/routing',
        'serialization/custom',
        'compression',
      ],
    },
    {
      type: 'category',
      label: 'Security',
      items: [
        'security/tls',
        'security/sasl',
        'security/oauth',
      ],
    },
    {
      type: 'category',
      label: 'Stream Processing',
      items: [
        'streams/index',
        'streams/operators',
        'streams/testing',
      ],
    },
    {
      type: 'category',
      label: 'Operations & Administration',
      items: [
        'admin/cluster-discovery',
        'observability',
        'health-checks',
        'admin/topic-identifiers',
        'admin/describe-topics',
        'admin/partition-expansion',
        'admin/detailed-mutations',
        'admin/detailed-share-group-offsets',
        'admin/transaction-remediation',
        'admin/replica-log-directories',
        'admin/streams-group-management',
        'admin/group-listing',
        'admin/share-group-offset-queries',
        'admin/member-removal',
        'admin/controller-unregistration',
      ],
    },
    {
      type: 'category',
      label: 'Testing',
      items: [
        'testing',
        'testing/fault-injection',
      ],
    },
    {
      type: 'category',
      label: 'Performance & Reliability',
      items: [
        'performance',
        'benchmarks',
        'stress-tests',
        'soak-tests',
      ],
    },
    'api-compatibility',
  ],
};

export default sidebars;
